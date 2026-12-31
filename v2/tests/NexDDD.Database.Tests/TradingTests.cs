using NexDDD.Authorization;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.Idempotency;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>在隔离实例中一次性建立交易表，各场景使用独立的账户和支付号。</summary>
public sealed class TradingSchema : IAsyncLifetime
{
    /// <summary>建立共享交易表，为各场景分配独立账户，二十六和二十七号分别验证连接池耗尽与提交确认丢失。</summary>
    /// <returns>隔离数据库初始化并保存后完成，未指定数据库时由测试特性跳过用例。</returns>
    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(TestDatabase.Engine))
            return;
        var services = new ServiceCollection();
        services.AddTrading(TestDatabase.Configure);
        await using var host = services.BuildServiceProvider();
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        await TestDatabase.CreateSchemaAsync(db);
        for (var i = 1; i <= 27; i++)
            db.Add(new Account(i, 200));
        await db.SaveChangesAsync();
    }

    /// <summary>容器和数据库统一由外层隔离脚本销毁，测试夹具无需重复清理。</summary>
    /// <returns>已完成的释放任务。</returns>
    public Task DisposeAsync() => Task.CompletedTask;
}

/// <summary>通过真实交易、独立连接以及可控执行屏障核对入账与扣费结果。</summary>
public sealed partial class TradingTests : IClassFixture<TradingSchema>
{
    [DatabaseFact]
    public Task ConsumptionRecovery() => NexDDD.Tests.Contracts.ConsumptionContract.Run(
        new ServiceCollection().AddTrading(TestDatabase.Configure), true);

    [DatabaseFact]
    public async Task T01AndT02ConcurrentDuplicateAndFingerprintConflict()
    {
        var gate = new Gate();
        await using var host = Build(gate);
        var command = new PostPayment(1, "P", "M", "P1", 100);
        var first = Send(host, command);
        await gate.Ready(first);
        try
        {
            var active = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, command));
            Assert.Equal(ClaimStatus.Processing, active.Status);
        }
        finally
        {
            gate.Resume();
        }
        var receipt = await first;
        Assert.Equal(300, receipt.Balance);
        Assert.Equal(receipt, await Send(host, command with { Amount = 100.00m }));
        var conflict = await Assert.ThrowsAsync<IdempotencyException>(() =>
            Send(host, command with { Amount = 1000 }));
        Assert.Equal(ClaimStatus.Conflict, conflict.Status);
        await AssertState(host, 1, 300, 1);
    }

    [DatabaseFact]
    public async Task T03IndependentPaymentsConflictAndRetryFromANewScope()
    {
        var gate = new Gate();
        await using var host = Build(gate);
        var command = new PostPayment(2, "P", "M", "A1", 100);
        var first = Send(host, command);
        await gate.Ready(first);
        try
        {
            Assert.Equal(250, (await Send(host, command with { PaymentNo = "A2", Amount = 50 })).Balance);
        }
        finally
        {
            gate.Resume();
        }
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => first);
        await AssertState(host, 2, 250, 1);
        Assert.Equal(350, (await Send(host, command)).Balance);
        await AssertState(host, 2, 350, 2);
    }

    [DatabaseFact]
    public async Task T03ExplicitRetryReloadsOnlyAfterRollbackAndRejectsAmbientWork()
    {
        var gate = new Gate();
        await using var host = Build(gate);
        await using var entry = host.CreateAsyncScope();
        var retry = entry.ServiceProvider.GetRequiredService<IConcurrencyRetry>();
        var original = new PostPayment(15, "P", "M", "recalculate", 100);
        var first = retry.SendAsync(original, maxRetries: 1);
        await gate.Ready(first);
        try
        {
            Assert.Equal(250, (await Send(host, original with { PaymentNo = "other", Amount = 50 })).Balance);
        }
        finally { gate.Resume(); }
        Assert.Equal(350, (await first).Balance);
        await AssertState(host, 15, 350, 2);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => retry.SendAsync(original, -1));
        await using var unit = await entry.ServiceProvider.GetRequiredService<IUnitOfWorkManager>().BeginAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => retry.SendAsync(original, 1));
    }

    [DatabaseFact]
    public async Task T06ExplicitConcurrencyRetryDoesNotRepeatUnknownCommit()
    {
        var fault = new LoseConfirmation();
        await using var host = Build(fault: fault, unreadable: true);
        await using var scope = host.CreateAsyncScope();
        var retry = scope.ServiceProvider.GetRequiredService<IConcurrencyRetry>();
        var command = new PostPayment(16, "P", "M", "uncertain", 100);
        var unknown = await Assert.ThrowsAsync<IdempotencyException>(() => retry.SendAsync(command, 2));
        Assert.Equal(ClaimStatus.Uncertain, unknown.Status);
        Assert.True(fault.Thrown);
        await AssertState(host, 16, 300, 1);
    }

    [DatabaseFact]
    public async Task T04NestedFailureRollsBackLedgerBalanceAndClaim()
    {
        var services = new ServiceCollection();
        services.AddTrading(TestDatabase.Configure).AddHandler<FailHandler>()
            .AddCommandBehavior(typeof(FailAfterSave));
        await using var host = services.BuildServiceProvider(true);
        var request = new PostPayment(8, "P", "M", "T4", 100);
        await Assert.ThrowsAsync<RollbackOnlyException>(() => Send(host, request));
        await AssertState(host, 8, 200, 0);
        await using var check = host.CreateAsyncScope();
        var store = check.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        Assert.Null(await store.InspectAsync(new PaymentPolicy().Describe(request).Key("single"), default));
    }

    /// <summary>在已经写入余额和流水后尝试嵌套操作。</summary>
    private sealed class FailAfterSave(IUnitOfWorkManager manager, ICommandDispatcher dispatcher, TradingContext db)
        : ICommandBehavior<PostPayment, Receipt>
    {
        public async Task<Receipt> InvokeAsync(PostPayment request, Func<CancellationToken, Task<Receipt>> next,
            CancellationToken ct)
        {
            var receipt = await next(ct);
            await manager.Current!.SaveChangesAsync(ct);
            Assert.True(await db.Set<Ledger>().AnyAsync(x => x.PaymentNo == request.PaymentNo, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => dispatcher.SendAsync(new Fail(), ct));
            return receipt;
        }
    }

    /// <summary>作为资金操作的后续本地步骤触发预期异常。</summary>
    private sealed record Fail : ICommand;

    /// <summary>模拟无法完成的嵌套业务规则。</summary>
    private sealed class FailHandler : ICommandHandler<Fail>
    {
        public Task HandleAsync(Fail command, CancellationToken ct) => throw new ArgumentException("后续步骤失败。");
    }

    [DatabaseFact]
    public async Task T05StaleOwnerCannotCommitOrReleaseReplacement()
    {
        await using var host = Build();
        await using var first = host.CreateAsyncScope();
        var sp = first.ServiceProvider;
        var store = sp.GetRequiredService<IIdempotencyStore>();
        var key = IdempotencyRule.Digest("test", "takeover");
        var now = TimeProvider.System.GetUtcNow();
        var old = new ExecutionRecord(key, "old", "fingerprint", now.AddMinutes(-1), false);
        var replacement = old with { Owner = "new", Until = now.AddMinutes(1) };
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(old, false, default));
        Assert.Equal(ClaimStatus.Uncertain, await store.ClaimAsync(replacement, false, default));
        await using (var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
        {
            var account = await sp.GetRequiredService<IRepository<Account, long>>().GetAsync(3);
            account.Post("single", "P", "M", "T5", 100, false, now);
            await unit.SaveChangesAsync();
            Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(replacement, true, default));
            var lost = await Assert.ThrowsAsync<IdempotencyException>(() =>
                store.CompleteAsync(old, now.AddDays(1), default));
            Assert.Equal(ClaimStatus.LostOwnership, lost.Status);
            await Assert.ThrowsAsync<RollbackOnlyException>(() => unit.CompleteAsync());
        }
        await store.ReleaseAsync(old, default);
        Assert.Equal("new", (await store.InspectAsync(key, default))!.Owner);
        await AssertState(host, 3, 200, 0);
        await using (var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
        {
            var account = await sp.GetRequiredService<IRepository<Account, long>>().GetAsync(3);
            account.Post("single", "P", "M", "T5", 100, false, now);
            await store.CompleteAsync(replacement, now.AddDays(1), default);
            await unit.CompleteAsync();
        }
        await AssertState(host, 3, 300, 1);
    }

    [DatabaseFact]
    public async Task T06LostConfirmationReadsTrustedRecordOrReportsUncertain()
    {
        var fault = new LoseConfirmation();
        await using var host = Build(fault: fault);
        var request = new PostPayment(4, "P", "M", "T6", 100);
        var recovered = await Send(host, request);
        Assert.True(fault.Thrown);
        Assert.Equal(300, recovered.Balance);
        Assert.Equal(recovered, await Send(host, request));
        await AssertState(host, 4, 300, 1);

        var unavailable = new LoseConfirmation();
        await using var failed = Build(fault: unavailable, unreadable: true);
        var other = request with { AccountId = 5, PaymentNo = "T6B" };
        var unknown = await Assert.ThrowsAsync<IdempotencyException>(() => Send(failed, other));
        Assert.True(unavailable.Thrown);
        Assert.Equal(ClaimStatus.Uncertain, unknown.Status);
        await AssertState(host, 5, 300, 1);
        Assert.Equal(300, (await Send(host, other)).Balance);
        await AssertState(host, 5, 300, 1);
    }

    [DatabaseFact]
    public async Task ReplayedDebitAndInsufficientBalanceNeverCreateExtraEntries()
    {
        await using var host = Build();
        var debit = new PostPayment(6, "P", "M", "D1", 80, true);
        Assert.Equal(120, (await Send(host, debit)).Balance);
        Assert.Equal(120, (await Send(host, debit)).Balance);
        await Assert.ThrowsAsync<DomainException>(() => Send(host, debit with { Amount = 150, PaymentNo = "D2" }));
        await AssertState(host, 6, 120, 1);
    }

    [DatabaseFact]
    public async Task OnlyOneConcurrentDebitCanSucceed()
    {
        var gate = new Gate();
        await using var host = Build(gate);
        var debit = new PostPayment(7, "P", "M", "D3", 150, true);
        var first = Send(host, debit);
        await gate.Ready(first);
        try
        {
            Assert.Equal(50, (await Send(host, debit with { PaymentNo = "D4" })).Balance);
        }
        finally
        {
            gate.Resume();
        }
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => first);
        await Assert.ThrowsAsync<DomainException>(() => Send(host, debit));
        await AssertState(host, 7, 50, 1);
    }

    [DatabaseFact]
    public async Task T13RevokedPermissionPreventsCompletedReceipt()
    {
        var services = new ServiceCollection();
        var permission = new PostingPermission();
        services.AddTrading(TestDatabase.Configure);
        services.AddSingleton<IPermissionPolicy<PostPayment>>(permission);
        await using var host = services.BuildServiceProvider(true);
        var request = new PostPayment(12, "P", "M", "revoke", 100);
        Assert.Equal(300, (await Send(host, request)).Balance);
        permission.Granted = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send(host, request));
        await AssertState(host, 12, 300, 1);
    }

    /// <summary>模拟服务端撤销同一账户的访问权，重复提交也要重新判断。</summary>
    private sealed class PostingPermission : IPermissionPolicy<PostPayment>
    {
        public bool Granted { get; set; } = true;
        public ValueTask<bool> AllowsAsync(PostPayment request, CancellationToken ct) =>
            ValueTask.FromResult(Granted && request.AccountId == 12);
    }

    private static ServiceProvider Build(Gate? gate = null, LoseConfirmation? fault = null, bool unreadable = false)
    {
        var services = new ServiceCollection();
        var builder = services.AddTrading(options =>
        {
            TestDatabase.Configure(options);
            if (fault is not null)
                options.AddInterceptors(fault);
        });
        if (gate is not null)
        {
            services.AddSingleton(gate);
            builder.AddCommandBehavior(typeof(PausePosting));
        }
        if (unreadable)
            services.AddScoped<ICompletedResult<PostPayment, Receipt>, UnavailableReceipt>();
        return services.BuildServiceProvider(true);
    }

    private static async Task<Receipt> Send(IServiceProvider host, PostPayment command)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandDispatcher>().SendAsync(command);
    }

    private static async Task AssertState(IServiceProvider host, long id, decimal balance, int entries)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        var account = await db.Set<Account>().SingleAsync(x => x.Id == id);
        Assert.Equal(balance, account.Balance);
        Assert.Equal(entries + 1, account.Version);
        Assert.Equal(entries, await db.Set<Ledger>().CountAsync(x => x.AccountId == id));
    }

    /// <summary>在第一个执行者读取账户后暂停，保证竞争请求稳定复现。</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Ready(Task operation)
        {
            var first = await Task.WhenAny(operation, _entered.Task).WaitAsync(TimeSpan.FromSeconds(30));
            await first;
            Assert.True(_entered.Task.IsCompleted);
        }

        public Task PauseAsync(CancellationToken ct) =>
            _entered.TrySetResult() ? _release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct) : Task.CompletedTask;

        public void Resume() => _release.TrySetResult();
    }

    /// <summary>业务处理后、首次写入前暂停，保持竞争双方读取同一旧版本。领域事件发生时已经持有行锁。</summary>
    /// <param name="gate">只暂停首个请求的测试屏障。</param>
    private sealed class PausePosting(Gate gate) : ICommandBehavior<PostPayment, Receipt>
    {
        /// <summary>等待业务完成读取和计算，再允许另一请求抢先提交。</summary>
        /// <param name="request">正在竞争的支付请求。</param>
        /// <param name="next">实际记账处理器。</param>
        /// <param name="ct">传入处理器和屏障的取消信号。</param>
        /// <returns>供外层继续保存并检查版本的业务回执。</returns>
        public async Task<Receipt> InvokeAsync(PostPayment request, Func<CancellationToken, Task<Receipt>> next,
            CancellationToken ct)
        {
            var receipt = await next(ct);
            await gate.PauseAsync(ct);
            return receipt;
        }
    }

    /// <summary>在真实提交完成而调用方尚未获得确认的窗口中断返回。</summary>
    private sealed class LoseConfirmation : DbTransactionInterceptor
    {
        public bool Thrown { get; private set; }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken ct = default)
        {
            if (!Thrown && eventData.Context!.ChangeTracker.Entries<Account>().Any())
            {
                Thrown = true;
                throw new IOException("模拟丢失提交确认。");
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>模拟核对时暂时无法读取业务明细。</summary>
    private sealed class UnavailableReceipt : ICompletedResult<PostPayment, Receipt>
    {
        public Task<Receipt> ReadAsync(PostPayment command, CancellationToken ct) =>
            throw new IOException("核对证据暂不可用。");
    }
}
