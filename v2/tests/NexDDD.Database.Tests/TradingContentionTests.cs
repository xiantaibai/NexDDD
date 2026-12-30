using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Tests.Contracts;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>在真实数据库上检验热点队列、幂等首次写入与整笔事务回滚的协作边界。</summary>
public sealed partial class TradingTests
{
    /// <summary>创建独立的交易宿主，按需复现竞争窗口或计量数据库调用。</summary>
    /// <param name="gate">在第一笔交易读取账户后暂停的屏障。</param>
    /// <param name="probe">记录数据库行为的可选拦截器。</param>
    /// <param name="waiting">同账户允许排队的额外请求数。</param>
    /// <param name="native">是否选择 PostgreSQL 快速占位路径。</param>
    /// <param name="maxWait">单个请求在本机排队的最长时间，默认只响应请求取消。</param>
    /// <returns>共用隔离数据库、各自持有队列的宿主，调用者负责释放。</returns>
    private static ServiceProvider QueuedHost(Gate? gate = null, IInterceptor? probe = null,
        int waiting = 8, bool native = true, TimeSpan? maxWait = null)
    {
        var services = new ServiceCollection();
        var nex = services.AddTrading(options =>
        {
            TestDatabase.Configure(options);
            if (probe != null) options.AddInterceptors(probe);
        });
        // 与交易应用使用相同的账户资源键，不在单例选择器中捕获宿主。
        static string AccountKey(PostPayment payment) => payment.AccountId.ToString(CultureInfo.InvariantCulture);
        if (maxWait.HasValue) nex.AddCommandQueue<PostPayment>(AccountKey, waiting, maxWait.Value);
        else nex.AddCommandQueue<PostPayment>(AccountKey, waiting);
        if (native) nex.UsePostgreSqlClaimInsert();
        if (gate != null)
        {
            services.AddSingleton(gate);
            nex.AddCommandBehavior(typeof(PausePosting));
        }
        return services.BuildServiceProvider(true);
    }

    /// <summary>同一付款先执行幂等判定，不同付款排队超时后释放自己的占位，不能提交或影响持有者。</summary>
    /// <returns>在真实数据库核对超时前后的账务、重试回执和最终流水，验证没有重复扣款。</returns>
    [DatabaseFact]
    public async Task QueueTimeoutReleasesOnlyItsOwnClaimAndAllowsSamePaymentRetry()
    {
        using var probe = new DecisionProbe();
        var gate = new Gate();
        await using var host = QueuedHost(gate, waiting: 1, maxWait: TimeSpan.FromMilliseconds(250));
        var held = new PostPayment(24, "P", "M", "deadline-owner", 5, true);
        var next = held with { PaymentNo = "deadline-waiter", Amount = 7 };
        var first = Send(host, held);
        await gate.Ready(first);
        try
        {
            await Assert.ThrowsAsync<LockUnavailableException>(() => Send(host, next).WaitAsync(TimeSpan.FromSeconds(10)));
            var duplicate = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, held));
            Assert.Equal(ClaimStatus.Processing, duplicate.Status);
            Assert.Equal(new[] { "acquired", "timeout" }, probe.Results("command.queue"));
        }
        finally { gate.Resume(); }
        Assert.Equal(195, (await first).Balance);
        await AssertState(host, 24, 195, 1);
        var receipt = await Send(host, next);
        Assert.Equal(188, receipt.Balance);
        Assert.Equal(receipt, await Send(host, next));
        Assert.Equal(new[] { "acquired", "acquired", "processing", "acquired", "completed" },
            probe.Results("command.claim"));
        await AssertState(host, 24, 188, 2);
    }

    /// <summary>同键重放和指纹冲突须先于排队判定。满队列拒绝的请求不得留下阻止重试的占位。</summary>
    /// <returns>逐笔核对重试、同账户连续余额、版本及流水数量后完成。</returns>
    [DatabaseFact]
    public async Task DuplicateAndBusyAreDistinctAndRejectedPaymentCanRetry()
    {
        using var probe = new DecisionProbe();
        var gate = new Gate();
        await using var host = QueuedHost(gate, waiting: 0);
        var command = new PostPayment(19, "P", "M", "held", 1);
        var other = command with { PaymentNo = "busy" };
        var first = Send(host, command);
        await gate.Ready(first);
        try
        {
            var duplicate = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, command));
            Assert.Equal(ClaimStatus.Processing, duplicate.Status);
            var changed = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, command with { Amount = 2 }));
            Assert.Equal(ClaimStatus.Conflict, changed.Status);
            await Assert.ThrowsAsync<LockUnavailableException>(() => Send(host, other));
        }
        finally { gate.Resume(); }
        Assert.Equal(201, (await first).Balance);
        Assert.Equal(202, (await Send(host, other)).Balance);
        Assert.Equal(await first, await Send(host, command));
        Assert.Equal(new[] { "acquired", "processing", "conflict", "acquired", "acquired", "completed" },
            probe.Results("command.claim"));
        Assert.Equal(new[] { "acquired", "busy", "acquired" }, probe.Results("command.queue"));

        await using var queued = QueuedHost();
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => Send(queued, command with { PaymentNo = $"burst-{i}" })));
        Assert.Equal(Enumerable.Range(203, 8).Select(x => (decimal)x), results.Select(x => x.Balance).Order());
        await AssertState(queued, 19, 210, 10);
    }

    /// <summary>两个进程内队列不共享互斥，第一宿主读取旧版本后必须回滚，再从新作用域重新计算余额。</summary>
    /// <returns>两个宿主各成功提交一次且未重复入账后完成。</returns>
    [DatabaseFact]
    public async Task IndependentQueuesStillRequireVersionCheckAndConfirmedRollback()
    {
        var gate = new Gate();
        await using var a = QueuedHost(gate);
        await using var b = QueuedHost();
        await using var scope = a.CreateAsyncScope();
        var command = new PostPayment(20, "P", "M", "host-a", 12);
        var first = scope.ServiceProvider.GetRequiredService<IConcurrencyRetry>().SendAsync(command, 1);
        await gate.Ready(first);
        try
        {
            var second = await Send(b, command with { PaymentNo = "host-b", Amount = 7 });
            Assert.Equal(207, second.Balance);
        }
        finally { gate.Resume(); }
        Assert.Equal(219, (await first).Balance);
        Assert.Equal(await first, await Send(b, command));
        await AssertState(a, 20, 219, 2);
    }

    /// <summary>以数据库驱动执行的实际命令核对首次占位成本，并验证已有记录仍按所有权与过期时间处理。</summary>
    /// <returns>启用和未启用快速路径均完成条件接管和释放后结束。</returns>
    [DatabaseFact]
    public async Task FreshClaimSavesOneDatabaseCommandOnlyForOptedInPostgres()
    {
        foreach (var native in new[] { false, true })
        {
            var probe = new ClaimCommands();
            await using var host = QueuedHost(probe: probe, native: native);
            await using var scope = host.CreateAsyncScope();
            var store = scope.ServiceProvider.GetProvider<IIdempotencyStore>();
            var now = DateTimeOffset.UtcNow;
            var old = new ExecutionRecord(Guid.NewGuid().ToString("N"), "old", null, now.AddMinutes(-5), false);
            Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(old, false, default));
            Assert.Equal(native && TestDatabase.Engine == "postgres" ? 1 : 2, probe.Calls);
            var next = old with { Owner = "new", Until = now.AddMinutes(5) };
            Assert.Equal(ClaimStatus.Uncertain, await store.ClaimAsync(next, false, default));
            Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(next, true, default));
            await store.ReleaseAsync(old, default);
            Assert.Equal(next.Owner, (await store.InspectAsync(old.Key, default))!.Owner);
            await store.ReleaseAsync(next, default);
            Assert.Null(await store.InspectAsync(old.Key, default));
        }
    }

    /// <summary>第二批发生真实唯一键冲突时，第一批也必须回滚，且不改变调用者的保存点配置。</summary>
    /// <returns>分别验证上下文原本启用和关闭保存点两种情况。</returns>
    [DatabaseFact]
    public async Task FailedBatchRollsBackEarlierWritesAndRestoresSavepointSetting()
    {
        foreach (var enabled in new[] { true, false })
        {
            var probe = new SaveSettings();
            await using var host = QueuedHost(probe: probe);
            await using var scope = host.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<TradingContext>();
            db.Database.AutoSavepointsEnabled = enabled;
            await using (var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
            {
                db.Add(new Account(901, 200));
                await unit.SaveChangesAsync();
                Assert.Equal(enabled, db.Database.AutoSavepointsEnabled);
                db.Add(new Account(1, 200));
                await Assert.ThrowsAsync<DbUpdateException>(() => unit.SaveChangesAsync());
                Assert.Equal(enabled, db.Database.AutoSavepointsEnabled);
                Assert.True(unit.IsRollbackOnly);
                await Assert.ThrowsAsync<RollbackOnlyException>(() => unit.CompleteAsync());
            }
            Assert.Equal(new[] { false, false }, probe.Settings);
            await using var check = host.CreateAsyncScope();
            var fresh = check.ServiceProvider.GetRequiredService<TradingContext>();
            Assert.False(await fresh.Set<Account>().AnyAsync(x => x.Id == 901));
        }
    }

    /// <summary>新付款在单条查询中完成唯一流水检查及聚合加载，子查询不能改变外层仓储的跟踪方式。</summary>
    /// <returns>在真实驱动上确认读取次数、原回执重放、缺失账户和跟踪行为。</returns>
    [DatabaseFact]
    public async Task FreshPostingUsesOneBusinessReadAndKeepsWriteTracking()
    {
        var probe = new ClaimCommands();
        await using var host = QueuedHost(probe: probe);
        var payment = new PostPayment(25, "P", "M", "combined-read", 6);
        var receipt = await Send(host, payment);
        Assert.Equal(206, receipt.Balance);
        Assert.Equal(1, probe.BusinessReads);
        Assert.Equal(1, probe.CombinedReads);
        Assert.Equal(receipt, await Send(host, payment));
        await Assert.ThrowsAsync<EntityNotFoundException>(() =>
            Send(host, payment with { AccountId = 999999, PaymentNo = "unknown-account" }));
        await AssertState(host, 25, 206, 1);

        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TradingContext>();
        var entries = services.GetRequiredService<ILinqQuery<Ledger>>().Query();
        var read = services.GetRequiredService<IReadRepository<Account, long>>();
        var write = services.GetRequiredService<IRepository<Account, long>>();
        var detached = await read.SingleOrDefaultAsync(x => x.Id == 25 && entries.Any(l => l.AccountId == x.Id));
        Assert.NotNull(detached);
        Assert.Equal(EntityState.Detached, db.Entry(detached).State);
        var tracked = await write.SingleOrDefaultAsync(x => x.Id == 25 && entries.Any(l => l.AccountId == x.Id));
        Assert.NotNull(tracked);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);
    }

    /// <summary>逐条统计实际访问占位表及业务表的命令，不保留 SQL 或业务参数。</summary>
    private sealed class ClaimCommands : DbCommandInterceptor
    {
        /// <summary>当前顺序执行的占位测试中，访问幂等表的命令总次数。</summary>
        internal int Calls { get; private set; }

        /// <summary>业务账户或流水的查询次数，不包括写操作返回的结果集。</summary>
        internal int BusinessReads { get; private set; }

        /// <summary>同时访问账户及流水并包含存在性判断的查询次数。</summary>
        internal int CombinedReads { get; private set; }

        /// <summary>统计查询与返回数据行的写入，原样放行给数据库。</summary>
        /// <param name="command">即将执行的驱动命令。</param>
        /// <param name="eventData">当前数据库操作的上下文。</param>
        /// <param name="result">已有拦截结果。</param>
        /// <param name="ct">传递给驱动的取消信号。</param>
        /// <returns>未修改的读取拦截结果。</returns>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("NexExecutions", StringComparison.OrdinalIgnoreCase)) Calls++;
            if (eventData.CommandSource == CommandSource.LinqQuery)
            {
                var account = command.CommandText.Contains("Account", StringComparison.OrdinalIgnoreCase);
                var ledger = command.CommandText.Contains("Ledger", StringComparison.OrdinalIgnoreCase);
                if (account || ledger) BusinessReads++;
                if (account && ledger && command.CommandText.Contains("EXISTS", StringComparison.OrdinalIgnoreCase))
                    CombinedReads++;
            }
            return ValueTask.FromResult(result);
        }

        /// <summary>统计不返回数据行的写入，原样放行给数据库。</summary>
        /// <param name="command">即将执行的驱动命令。</param>
        /// <param name="eventData">当前数据库操作的上下文。</param>
        /// <param name="result">已有拦截结果。</param>
        /// <param name="ct">传递给驱动的取消信号。</param>
        /// <returns>未修改的写入拦截结果。</returns>
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("NexExecutions", StringComparison.OrdinalIgnoreCase)) Calls++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>从实际保存入口观察工作单元写入期间的自动保存点配置。</summary>
    private sealed class SaveSettings : SaveChangesInterceptor
    {
        /// <summary>按批次记录保存入口处的配置。</summary>
        internal List<bool> Settings { get; } = [];

        /// <summary>记录设置并放行，不代替实际数据库写入。</summary>
        /// <param name="eventData">持有本批次上下文的事件。</param>
        /// <param name="result">已有保存拦截结果。</param>
        /// <param name="ct">传递给数据库的取消信号。</param>
        /// <returns>未修改的保存拦截结果。</returns>
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            Settings.Add(eventData.Context!.Database.AutoSavepointsEnabled);
            return ValueTask.FromResult(result);
        }
    }
}
