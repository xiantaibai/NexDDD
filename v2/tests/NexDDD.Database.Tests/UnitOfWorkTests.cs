using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>以独立读取作用域核对自动、手动、提前保存与最终提交的真实事务行为。</summary>
public sealed class UnitOfWorkTests
{
    [DatabaseFact]
    public async Task NestedFailuresAndCriticalParticipantsRollbackEarlyWrites()
    {
        var services = new ServiceCollection();
        services.AddScoped<List<string>>();
        services.AddScoped<IUnitOfWorkParticipant, Critical>();
        var builder = services.AddNexDDD().AddHandler<Commands>().AddHandler<Subscriber>()
            .AddEntityFrameworkCore<Orders>(TestDatabase.Configure);
        Assert.Throws<InvalidOperationException>(() => builder.AddEntityFrameworkCore<Orders>(TestDatabase.Configure));
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await TestDatabase.CreateSchemaAsync(sp.GetRequiredService<Orders>());
        var dispatcher = sp.GetRequiredService<ICommandDispatcher>();
        var log = sp.GetRequiredService<List<string>>();

        await dispatcher.SendAsync(new Place(1));
        Assert.Equal(["opened", "follow", "saved", "confirmed", "critical"], log);
        Assert.True(await Exists(1));

        log.Clear();
        var failure = await Assert.ThrowsAsync<RollbackOnlyException>(() => dispatcher.SendAsync(new Place(2)));
        Assert.IsType<ArgumentException>(failure.InnerException);
        Assert.False(await Exists(2));
        Assert.DoesNotContain("critical", log);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(new Place(3)));
        Assert.False(await Exists(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(new Place(4)));
        Assert.False(await Exists(4));

        var manager = sp.GetRequiredService<IUnitOfWorkManager>();
        Assert.Null(manager.Current);
        await using var observer = host.CreateAsyncScope();
        var reader = observer.ServiceProvider.GetRequiredService<Orders>();
        var probe = reader.Set<Order>().AsNoTracking();
        if (reader.Database.IsSqlServer())
        {
            // 只约束这条观察语句，未提交行上的写锁须立即拒绝读取，不改变数据库隔离配置。
            probe = reader.Set<Order>().FromSqlRaw(
                "SELECT [Id] FROM [WorkOrders] WITH (READCOMMITTEDLOCK, NOWAIT)").AsNoTracking();
        }
        Assert.False(await probe.AnyAsync(row => row.Id == 5));
        await using (var unit = await manager.BeginAsync())
        {
            Assert.False(manager.Current is IUnitOfWork);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await manager.BeginAsync());
            await dispatcher.SendAsync(new Place(5));
            if (reader.Database.IsSqlServer())
            {
                var locked = await Assert.ThrowsAsync<SqlException>(() => probe.AnyAsync(row => row.Id == 5));
                Assert.Equal(1222, locked.Number);
            }
            else
                Assert.False(await probe.AnyAsync(row => row.Id == 5));
            await unit.CompleteAsync();
        }
        Assert.True(await probe.AnyAsync(row => row.Id == 5));
        Assert.True(await Exists(5));
        await using (await manager.BeginAsync())
            await dispatcher.SendAsync(new Place(6));
        Assert.False(await Exists(6));

        async Task<bool> Exists(long id)
        {
            await using var read = host.CreateAsyncScope();
            var context = read.ServiceProvider.GetRequiredService<Orders>();
            return await context.Set<Order>().AnyAsync(x => x.Id == id);
        }
    }

    /// <summary>记录订单操作中产生的两个批次的事件。</summary>
    private sealed class Order(long id) : AggregateRoot(id)
    {
        public void Open() => Raise(new Changed(Id, "opened"));
        public void Confirm() => Raise(new Changed(Id, "confirmed"));
    }

    /// <summary>传递订单变化发生时的主键和步骤。</summary>
    private sealed record Changed(long Id, string Step) : IDomainEvent;
    /// <summary>要求在命令中先写入一次订单。</summary>
    private sealed record Place(long Id) : ICommand;
    /// <summary>模拟内层命令处理失败。</summary>
    private sealed record Fail : ICommand;

    /// <summary>演示保存后继续产生事件以及内层失败被捕获的路径。</summary>
    private sealed class Commands(IRepository<Order, long> repo, ICommandDispatcher dispatcher,
        IUnitOfWorkManager manager, List<string> log) : ICommandHandler<Place>, ICommandHandler<Fail>
    {
        public async Task HandleAsync(Place request, CancellationToken ct)
        {
            var order = new Order(request.Id);
            order.Open();
            await repo.AddAsync(order, ct);
            await manager.Current!.SaveChangesAsync(ct);
            Assert.True(await repo.AnyAsync(x => x.Id == request.Id, ct));
            log.Add("saved");
            order.Confirm();
            if (request.Id == 2)
                await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.SendAsync(new Fail(), ct));
        }

        public Task HandleAsync(Fail command, CancellationToken ct) => throw new ArgumentException("内层失败");
    }

    /// <summary>记录处理顺序，触发跟进事件以及禁止的保存重入。</summary>
    private sealed class Subscriber(List<string> log, DomainEventQueue events, IUnitOfWorkManager manager)
        : IDomainEventHandler<Changed>
    {
        public Task HandleAsync(Changed item, CancellationToken ct)
        {
            log.Add(item.Step);
            if (item.Id == 4)
                return manager.Current!.SaveChangesAsync(ct);
            if (item.Step == "opened")
                events.Enqueue(item with { Step = "follow" });
            return Task.CompletedTask;
        }
    }

    /// <summary>用关键参与者失败验证提前写入不会残留。</summary>
    private sealed class Critical(List<string> log, Orders db) : IUnitOfWorkParticipant
    {
        public Task BeforeCommitAsync(CancellationToken ct)
        {
            log.Add("critical");
            if (db.Set<Order>().Local.Any(o => o.Id == 3))
                throw new InvalidOperationException("关键审计失败。");
            return Task.CompletedTask;
        }
    }

    /// <summary>为工作单元测试单独映射订单。</summary>
    private sealed class Orders(DbContextOptions<Orders> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Order>().ToTable("WorkOrders");
            model.ConfigureNexDDD();
        }
    }
}
