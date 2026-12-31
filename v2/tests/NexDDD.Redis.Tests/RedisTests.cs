using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Provider.Redis;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.UnitOfWork;
using Npgsql;
using StackExchange.Redis;
using Xunit.Abstractions;

namespace NexDDD.Redis.Tests;

/// <summary>只在脚本创建专属 Redis 和 PostgreSQL 后运行跨组件故障测试。</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NEXDDD_REDIS_PORT") is null)
            Skip = "请运行 eng/with-redis.sh。";
    }
}

/// <summary>通过真实的键过期、所有权变化及事务提交验证 Redis 和业务库的故障边界。</summary>
public sealed class RedisTests(ITestOutputHelper output)
{
    [RedisFact]
    public async Task FailureWithoutTransactionPreservesClaimUntilVerification()
    {
        await using var redis = await Connect();
        var services = new ServiceCollection();
        var effects = new List<int>();
        services.AddSingleton(effects);
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddHandler<FailAfterEffect>().AddRedisIdempotency()
            .AddIdempotencyPolicy<SideEffect, EffectPolicy>();
        await using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
        var command = new SideEffect(Guid.NewGuid().ToString("N"));
        var failure = await Assert.ThrowsAsync<IdempotencyException>(() => dispatcher.SendAsync(command));
        Assert.Equal(ClaimStatus.Uncertain, failure.Status);
        Assert.IsType<TimeoutException>(failure.InnerException);
        var retry = await Assert.ThrowsAsync<IdempotencyException>(() => dispatcher.SendAsync(command));
        Assert.Equal(ClaimStatus.Processing, retry.Status);
        Assert.Single(effects);
    }

    [RedisFact]
    public async Task FailureInOuterBehaviorAfterDatabaseCommitDoesNotReleaseRedisClaim()
    {
        await using var redis = await Connect();
        var effects = new List<int>();
        var services = new ServiceCollection();
        services.AddSingleton(effects);
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddHandler<FailAfterEffect>().AddRedisIdempotency()
            .AddIdempotencyPolicy<SideEffect, EffectPolicy>().AddCommandBehavior(typeof(LateFailure))
            .AddEntityFrameworkCore<TradingContext>(options => options.UseNpgsql(ConnectionString()));
        await using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var dispatcher = sp.GetRequiredService<ICommandDispatcher>();
        var command = new SideEffect(Guid.NewGuid().ToString("N"), FailInside: false);
        var error = await Assert.ThrowsAsync<IdempotencyException>(() => dispatcher.SendAsync(command));
        Assert.Equal(ClaimStatus.Uncertain, error.Status);
        Assert.IsType<IOException>(error.InnerException);
        Assert.Null(sp.GetRequiredService<IUnitOfWorkManager>().Current);
        var retry = await Assert.ThrowsAsync<IdempotencyException>(() => dispatcher.SendAsync(command));
        Assert.Equal(ClaimStatus.Processing, retry.Status);
        Assert.Single(effects);
    }

    /// <summary>在内层工作单元已经提交并释放后模拟调用方失去响应。</summary>
    private sealed class LateFailure : ICommandBehavior<SideEffect, Unit>
    {
        public async Task<Unit> InvokeAsync(SideEffect command, Func<CancellationToken, Task<Unit>> next, CancellationToken ct)
        {
            await next(ct);
            throw new IOException("提交后响应失败。");
        }
    }

    /// <summary>模拟执行中或响应阶段可能抛错的外部操作。</summary>
    private sealed record SideEffect(string Key, bool FailInside = true) : ICommand;

    /// <summary>按外部操作号声明不允许超时自动重做的策略。</summary>
    private sealed class EffectPolicy : IIdempotencyPolicy<SideEffect>
    {
        public IdempotencyRule Describe(SideEffect request) => new("external", request.Key);
    }

    /// <summary>记录一次独立效果，再模拟响应超时。</summary>
    private sealed class FailAfterEffect(List<int> effects) : ICommandHandler<SideEffect>
    {
        public Task HandleAsync(SideEffect command, CancellationToken ct)
        {
            effects.Add(1);
            if (command.FailInside) throw new TimeoutException();
            return Task.CompletedTask;
        }
    }

    [RedisFact]
    public async Task StoreContract()
    {
        await using var redis = await Connect();
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        await NexDDD.Tests.Contracts.StoreContract.Run(services.AddNexDDD().AddRedisIdempotency());
    }

    [RedisFact]
    public async Task ConsumptionRecovery()
    {
        await using var redis = await Connect();
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        await NexDDD.Tests.Contracts.ConsumptionContract.Run(services.AddNexDDD().AddRedisIdempotency(), false);
    }

    private static string ConnectionString() => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
        Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
        Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
    }.ConnectionString;

    private static Task<ConnectionMultiplexer> Connect() => ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
    {
        EndPoints = { { "127.0.0.1", int.Parse(Environment.GetEnvironmentVariable("NEXDDD_REDIS_PORT")!) } },
        Password = Environment.GetEnvironmentVariable("NEXDDD_REDIS_PASSWORD"),
        AllowAdmin = false
    });

    [RedisFact]
    public async Task ExpiryTakeoverAndConditionalCompletion()
    {
        await using var redis = await Connect();
        output.WriteLine(redis.GetServer(redis.GetEndPoints().Single()).Version.ToString());
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddRedisIdempotency("cache");
        await using var host = services.BuildServiceProvider();
        host.ValidateNexDDD();
        var store = host.GetProvider<IIdempotencyStore>("cache");
        var claim = new ExecutionRecord("test", "first", "A", DateTimeOffset.UtcNow.AddMinutes(1), false);
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(claim, false, default));
        Assert.Equal(ClaimStatus.Processing, await store.ClaimAsync(claim, true, default));
        Assert.Equal(ClaimStatus.Conflict, await store.ClaimAsync(claim with { Fingerprint = "B" }, false, default));
        await store.ReleaseAsync(claim, default);
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(claim with { Until = DateTimeOffset.UtcNow.AddSeconds(-1) }, false, default));
        var later = claim with { Owner = "second" };
        Assert.Equal(ClaimStatus.Uncertain, await store.ClaimAsync(later, false, default));
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(later, true, default));
        await Assert.ThrowsAsync<IdempotencyException>(() => store.CompleteAsync(claim, claim.Until, default));
        await store.ReleaseAsync(claim, default);
        Assert.Equal(later.Owner, (await store.InspectAsync(claim.Key, default))!.Owner);
        await store.CompleteAsync(later, DateTimeOffset.UtcNow.AddSeconds(2), default);
        await store.ReleaseAsync(later, default);
        Assert.Equal(ClaimStatus.Completed, await store.ClaimAsync(later, true, default));
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync("nexddd:execution:test");
        Assert.InRange(ttl!.Value.TotalSeconds, 0.01, 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await store.InspectAsync(claim.Key, timeout.Token) != null) await Task.Delay(50, timeout.Token);
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(claim, false, default));
    }

    /// <summary>暂停本次隔离实例直到续期超过租期，随后断开专用客户端连接并核对新持有者不受旧租约影响。</summary>
    /// <returns>旧持有者必须观察到取消，重连后同一资源可以重新申请且只能由新持有者释放。</returns>
    [RedisFact]
    public async Task TimedOutRenewalAndClientDisconnectPreserveTheReplacementLease()
    {
        await using var redis = await Connect();
        await using var control = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", int.Parse(Environment.GetEnvironmentVariable("NEXDDD_REDIS_PORT")!) } },
            Password = Environment.GetEnvironmentVariable("NEXDDD_REDIS_PASSWORD"),
            AllowAdmin = true
        });
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddRedisLock();
        await using var host = services.BuildServiceProvider();
        var locks = host.GetProvider<IDistributedLock>();
        var rule = new LockRule("pause", "isolated", TimeSpan.FromSeconds(1));
        var db = redis.GetDatabase();
        var admin = control.GetDatabase();
        var client = (long)await db.ExecuteAsync("CLIENT", "ID");
        await using var old = await locks.TryAcquireAsync(rule);
        Assert.NotNull(old);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = old.Lost.Register(() => lost.TrySetResult());
        await admin.ExecuteAsync("CLIENT", "PAUSE", 2500, "ALL");
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(old.Lost.IsCancellationRequested);
        // 服务恢复后只断开本用例的数据连接，独立控制连接负责确认断开而不参与锁操作。
        Assert.Equal(1, (long)await admin.ExecuteAsync("CLIENT", "KILL", "ID", client));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            await Task.Delay(100, deadline.Token);
            try
            {
                if ((long)await db.ExecuteAsync("CLIENT", "ID").WaitAsync(deadline.Token) != client) break;
            }
            catch (RedisConnectionException) { /* 重连尚未完成，仍受本轮期限约束。 */ }
        }
        await using var replacement = await locks.TryAcquireAsync(rule);
        Assert.NotNull(replacement);
        await old.DisposeAsync();
        Assert.Null(await locks.TryAcquireAsync(rule));
        Assert.False(replacement.Lost.IsCancellationRequested);
        await replacement.DisposeAsync();
        await using var next = await locks.TryAcquireAsync(rule);
        Assert.NotNull(next);
    }

    [RedisFact]
    public async Task RenewalAndLossNeverReleaseANewerLease()
    {
        await using var redis = await Connect();
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddRedisLock();
        using var host = services.BuildServiceProvider();
        var locks = host.GetProvider<IDistributedLock>();
        var rule = new LockRule("close", "report", TimeSpan.FromSeconds(1));
        await using var first = await locks.TryAcquireAsync(rule);
        Assert.NotNull(first);
        await Task.Delay(rule.Lease + TimeSpan.FromMilliseconds(250));
        Assert.False(first.Lost.IsCancellationRequested);
        Assert.Null(await locks.TryAcquireAsync(rule));
        var key = "nexddd:lock:" + rule.Key("single");
        await redis.GetDatabase().StringSetAsync(key, "replacement", TimeSpan.FromSeconds(30));
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listen = first.Lost.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await first.DisposeAsync();
        Assert.Equal("replacement", (string?)await redis.GetDatabase().StringGetAsync(key));
    }

    [RedisFact]
    public async Task LostLockRollsBackAndRedisFailureAfterCommitReportsUnknown()
    {
        await using var redis = await Connect();
        var connection = ConnectionString();
        var fault = new ForgetAfterCommit(redis);
        var services = new ServiceCollection();
        services.AddSingleton<IConnectionMultiplexer>(redis);
        services.AddNexDDD().AddHandler<IgnoreCancellation>().AddHandler<PostingHandler>().AddHandler<LedgerWriter>()
            .AddRedisIdempotency().AddIdempotencyPolicy<PostPayment, PaymentPolicy>()
            .AddRedisLock().AddCommandLock<LockedCommand, Resource>()
            .AddEntityFrameworkCore<TradingContext>(o => o.UseNpgsql(connection).AddInterceptors(fault));
        await using var host = services.BuildServiceProvider(true);
        await using (var setup = host.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<TradingContext>();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Account(1, 200));
            await db.SaveChangesAsync();
            var dispatch = setup.ServiceProvider.GetRequiredService<IDispatcher>();
            var failure = await Record.ExceptionAsync(() => dispatch.SendAsync(new LockedCommand()));
            Assert.True(failure is OperationCanceledException or RollbackOnlyException, failure?.ToString());
        }
        var command = new PostPayment(1, "P", "M", "independent", 100);
        await using (var scope = host.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
            Assert.False(await db.Set<Account>().AnyAsync(x => x.Id == 2));
            var dispatch = scope.ServiceProvider.GetRequiredService<IDispatcher>();
            fault.Key = "nexddd:execution:" + new PaymentPolicy().Describe(command).Key("single");
            var error = await Assert.ThrowsAsync<IdempotencyException>(() => dispatch.SendAsync(command));
            Assert.Equal(ClaimStatus.Uncertain, error.Status);
        }
        await using var fresh = host.CreateAsyncScope();
        var committed = fresh.ServiceProvider.GetRequiredService<TradingContext>();
        Assert.Equal(300, (await committed.Set<Account>().SingleAsync()).Balance);
        Assert.Single(await committed.Set<Ledger>().ToListAsync());
        Assert.Single(await committed.Set<AuditEntry>().ToListAsync());
    }

    /// <summary>声明需要在租约内创建第二个账户的测试命令。</summary>
    private sealed record LockedCommand : ICommand;

    /// <summary>将测试命令绑定到稳定资源，续期时检测丢锁。</summary>
    private sealed class Resource : ICommandLockPolicy<LockedCommand>
    {
        public LockRule Describe(LockedCommand request) => new("create", "second", TimeSpan.FromSeconds(1));
    }

    /// <summary>在已有提前保存的事务内删除锁，故意忽略取消并尝试返回成功。</summary>
    private sealed class IgnoreCancellation(IConnectionMultiplexer redis, TradingContext db,
        IUnitOfWorkManager manager) : ICommandHandler<LockedCommand>
    {
        public async Task HandleAsync(LockedCommand command, CancellationToken ct)
        {
            db.Add(new Account(2, 500));
            await manager.Current!.SaveChangesAsync(ct);
            var key = "nexddd:lock:" + new Resource().Describe(command).Key("single");
            Assert.True(await redis.GetDatabase().KeyDeleteAsync(key));
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => cancelled.TrySetResult());
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>在业务库已提交的回调内清除占位，使独立完成脚本实际返回失败。</summary>
    private sealed class ForgetAfterCommit(IConnectionMultiplexer redis) : DbTransactionInterceptor
    {
        public string? Key { get; set; }
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            if (Key != null) Assert.True(await redis.GetDatabase().KeyDeleteAsync(Key));
        }
    }
}
