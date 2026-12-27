using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>通过实际 SQL 和共享事务标识核对内层保存、事件顺序及外层回滚。</summary>
public sealed class CommandEventTests
{
    /// <summary>用一个隔离表依次验证自动提交、嵌套失败、手动放弃和删除后事件。</summary>
    /// <returns>全部业务事实均由无跟踪查询读回，避免本地实体造成假阳性。</returns>
    [DatabaseFact]
    public async Task CommandsFlushBeforeEventsAndOnlyOwnerCommits()
    {
        var services = new ServiceCollection();
        services.AddScoped<Journal>();
        services.AddNexDDD().AddHandler<Writer>().AddHandler<Observer>()
            .AddEntityFrameworkCore<Store>(TestDatabase.Configure);
        await using var root = services.BuildServiceProvider(true);
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<Store>();
        await TestDatabase.CreateSchemaAsync(db);
        var commands = sp.GetRequiredService<ICommandDispatcher>();
        var journal = sp.GetRequiredService<Journal>();
        var manager = sp.GetRequiredService<IUnitOfWorkManager>();

        await commands.SendAsync(new Start(10));
        Assert.Equal(["first", "child", "derived", "returned", "sibling"], journal.Steps);
        Assert.Equal([TransactionOutcome.Committed], journal.Outcomes);
        Assert.Null(manager.Current);

        // 子命令已保存并返回后，父事件失败仍须撤回所有数据。
        await Assert.ThrowsAsync<ApplicationException>(() => commands.SendAsync(new Start(20)));
        Assert.Equal(TransactionOutcome.RolledBack, journal.Outcomes.Last());

        // 在同一个容器作用域继续手动事务，命令返回前子事件已经完成。
        await using (await manager.BeginAsync())
        {
            await commands.SendAsync(new Start(30));
            Assert.True(await db.Set<Entry>().AsNoTracking().AnyAsync(x => x.Id == 32));
        }
        Assert.Equal(TransactionOutcome.RolledBack, journal.Outcomes.Last());

        // 普通嵌套命令也必须在返回调用方之前写入并分发。
        await commands.SendAsync(new Direct(40));
        await commands.SendAsync(new Remove(40));
        Assert.Equal("removed", journal.Steps.Last());
        // 即使订阅者吃掉策略异常，事务也必须回滚。复用作用域的下一次普通调用不受污染。
        var strict = new ServiceCollection();
        strict.AddScoped<Journal>();
        strict.AddNexDDD().ConfigureDomainEventCommands(o => o.Detection = EventCommandDetection.Throw)
            .AddHandler<Writer>().AddHandler<Observer>().AddEntityFrameworkCore<Store>(TestDatabase.Configure);
        await using var strictRoot = strict.BuildServiceProvider(true);
        await using var strictScope = strictRoot.CreateAsyncScope();
        var guarded = strictScope.ServiceProvider.GetRequiredService<IDispatcher>();
        var rejected = await Assert.ThrowsAsync<RollbackOnlyException>(() => guarded.SendAsync(new Start(50)));
        Assert.Contains("NEX_EVENT_COMMAND", rejected.InnerException!.Message);
        var strictJournal = strictScope.ServiceProvider.GetRequiredService<Journal>();
        Assert.Equal([TransactionOutcome.RolledBack], strictJournal.Outcomes);
        Assert.DoesNotContain("child", strictJournal.Steps);
        await guarded.SendAsync(new Direct(60));
        await using var read = root.CreateAsyncScope();
        Assert.Equal(new long[] { 10, 11, 12, 41, 60, 61 }, await read.ServiceProvider.GetRequiredService<Store>()
            .Set<Entry>().AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
    }

    /// <summary>记录跨处理器的执行次序以及独立的事务结束信号。</summary>
    private sealed class Journal
    {
        /// <summary>各次调用执行的步骤。</summary>
        public List<string> Steps { get; } = [];
        /// <summary>最外层释放事务时给出的最终结果。</summary>
        public List<TransactionOutcome> Outcomes { get; } = [];
        /// <summary>第一步观察到的事务标识，供子命令与事件核对。</summary>
        public Guid Transaction { get; set; }
    }

    /// <summary>映射合成流水并维护领域事件来源。</summary>
    /// <param name="options">当前测试库的隔离选项。</param>
    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        /// <summary>单独建表并应用事件集合忽略和标识约定。</summary>
        /// <param name="model">当前测试上下文的关系模型。</param>
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Entry>().ToTable("EventWrites").Property(x => x.Generated).HasDefaultValue(73);
            model.ConfigureNexDDD();
        }
    }

    /// <summary>以外部分配的主键观察各轮保存的数据。</summary>
    /// <param name="id">合成记录号。</param>
    private sealed class Entry(long id) : AggregateRoot(id)
    {
        /// <summary>由数据库在插入时填充，用于验证分发前已回读生成值。</summary>
        public int Generated { get; private set; }

        /// <summary>为当前记录生成带步骤标记的本地事件。</summary>
        /// <param name="step">关联查询和回调的步骤名。</param>
        public void Record(string step) => Raise(new Changed(Id, step));
    }

    /// <summary>驱动最外层命令及其事件。</summary>
    /// <param name="Id">首行标识。</param>
    private sealed record Start(long Id) : ICommand;
    /// <summary>由外层处理器直接调度内层命令。</summary>
    /// <param name="Id">待写入行标识。</param>
    private sealed record Direct(long Id) : ICommand;
    /// <summary>删除已有记录并保留其最后一个事实。</summary>
    /// <param name="Id">待删除行标识。</param>
    private sealed record Remove(long Id) : ICommand;
    /// <summary>测试内层管线返回真实业务结果的时机。</summary>
    /// <param name="Id">新记录标识。</param>
    private sealed record Child(long Id) : ICommand<long>;
    /// <summary>要求事件处理器用数据库查询核对记录的最新状态。</summary>
    /// <param name="Id">变更行标识。</param>
    /// <param name="Step">当前事件类型标记。</param>
    private sealed record Changed(long Id, string Step) : IDomainEvent;

    /// <summary>在同一上下文内生成父子记录，不直接调用数据库保存。</summary>
    /// <param name="db">事务所属写上下文。</param>
    /// <param name="journal">该作用域的行为记录。</param>
    /// <param name="commands">用于普通的嵌套命令。</param>
    /// <param name="manager">用于观察工作单元的最终结果。</param>
    private sealed class Writer(Store db, Journal journal, ICommandDispatcher commands, IUnitOfWorkManager manager)
        : ICommandHandler<Start>, ICommandHandler<Direct>, ICommandHandler<Child, long>, ICommandHandler<Remove>
    {
        /// <summary>连续发出两个事件，确保子命令不会提前消费父层第二个事件。</summary>
        /// <param name="request">首行写入参数。</param>
        /// <param name="ct">命令取消信号。</param>
        /// <returns>交给工作单元继续处理的同步结果。</returns>
        public Task HandleAsync(Start request, CancellationToken ct)
        {
            journal.Transaction = db.Database.CurrentTransaction!.TransactionId;
            manager.Current!.OnFinished(result =>
            {
                journal.Outcomes.Add(result);
                return ValueTask.CompletedTask;
            });
            var entry = new Entry(request.Id);
            db.Add(entry);
            entry.Record("first");
            entry.Record("sibling");
            return Task.CompletedTask;
        }

        /// <summary>在外层处理器尚未返回时检查内层已经保存了事件引起的新行。</summary>
        /// <param name="request">子记录的标识。</param>
        /// <param name="ct">传给子命令和查询的取消信号。</param>
        /// <returns>本轮业务处理任务。</returns>
        public async Task HandleAsync(Direct request, CancellationToken ct)
        {
            journal.Transaction = db.Database.CurrentTransaction!.TransactionId;
            await commands.SendAsync(new Child(request.Id), ct);
            Assert.True(await db.Set<Entry>().AnyAsync(x => x.Id == request.Id + 1, ct));
        }

        /// <summary>写入内层记录并产生自己的事件。</summary>
        /// <param name="request">内层写入参数。</param>
        /// <param name="ct">命令取消信号。</param>
        /// <returns>实际写入的记录号。</returns>
        public Task<long> HandleAsync(Child request, CancellationToken ct)
        {
            Assert.Equal(journal.Transaction, db.Database.CurrentTransaction!.TransactionId);
            var child = new Entry(request.Id);
            db.Add(child);
            child.Record("child");
            return Task.FromResult(child.Id);
        }

        /// <summary>让已删除实体在保存时从跟踪器分离。</summary>
        /// <param name="request">现有记录的标识。</param>
        /// <param name="ct">读取时使用的取消信号。</param>
        /// <returns>删除标记完成的任务。</returns>
        public async Task HandleAsync(Remove request, CancellationToken ct)
        {
            journal.Transaction = db.Database.CurrentTransaction!.TransactionId;
            var entry = await db.Set<Entry>().SingleAsync(x => x.Id == request.Id, ct);
            entry.Record("removed");
            db.Remove(entry);
        }
    }

    /// <summary>直接查询当前事务，并在第一个事件中发出带返回值的内层命令。</summary>
    /// <param name="db">事件所在事务的上下文。</param>
    /// <param name="journal">保存调用顺序。</param>
    /// <param name="commands">当前作用域的命令入口。</param>
    private sealed class Observer(Store db, Journal journal, ICommandDispatcher commands) : IDomainEventHandler<Changed>
    {
        /// <summary>从数据库核对本次变更并追加应由同一事务保存的派生行。</summary>
        /// <param name="item">刚写入的业务事实。</param>
        /// <param name="ct">传给 SQL 与内层管线的取消信号。</param>
        /// <returns>事件处理及子命令的完成任务。</returns>
        public async Task HandleAsync(Changed item, CancellationToken ct)
        {
            journal.Steps.Add(item.Step);
            Assert.Equal(journal.Transaction, db.Database.CurrentTransaction!.TransactionId);
            Assert.Equal(item.Step != "removed", await db.Set<Entry>().AnyAsync(x => x.Id == item.Id, ct));
            if (item.Step != "removed")
                Assert.Equal(73, db.Set<Entry>().Local.Single(x => x.Id == item.Id).Generated);
            if (item.Step == "child")
            {
                var derived = new Entry(item.Id + 1);
                db.Add(derived);
                derived.Record("derived");
            }
            if (item.Step != "first") return;
            if (item.Id == 50)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => commands.SendAsync(new Child(item.Id + 1), ct));
                return;
            }
            Assert.Equal(item.Id + 1, await commands.SendAsync(new Child(item.Id + 1), ct));
            Assert.True(await db.Set<Entry>().AnyAsync(x => x.Id == item.Id + 2, ct));
            journal.Steps.Add("returned");
            if (item.Id == 20) throw new ApplicationException("模拟父事件在子命令返回后失败。");
        }
    }
}
