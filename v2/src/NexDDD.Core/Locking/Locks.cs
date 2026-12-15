using NexDDD.Integration;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Locking;

/// <summary>由业务选择独立于幂等键的受保护资源和租期，标识在租户内唯一。</summary>
public sealed record LockRule(string Operation, string Resource, TimeSpan Lease, string? Provider = null)
{
    public string Key(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(Resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentOutOfRangeException.ThrowIfLessThan(Lease, TimeSpan.FromMilliseconds(100));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Lease, TimeSpan.FromDays(1));
        return IdempotencyRule.Digest(scope, Operation, Resource);
    }
}

/// <summary>为命令选择单项资源锁，允许应用按需注册。</summary>
public interface ICommandLockPolicy<in T>
{
    LockRule Describe(T request);
}

/// <summary>在执行权丢失时发送取消信号，释放时只能移除自己的租约。</summary>
public interface ILockLease : IAsyncDisposable
{
    CancellationToken Lost { get; }
}

/// <summary>为命令、后台任务和独立调用提供立即尝试获取的分布式租约。</summary>
public interface IDistributedLock
{
    Task<ILockLease?> TryAcquireAsync(LockRule rule, CancellationToken ct = default);
}

/// <summary>受保护的业务资源已被其他执行者占用。</summary>
public sealed class LockUnavailableException() : Exception("操作资源正在使用。");

/// <summary>在同一分发作用域抑制嵌套命令重复获取资源。</summary>
internal sealed class CommandLockState
{
    public bool Active { get; set; }
}

/// <summary>在工作单元外持有租约，失锁时请求取消并否决尚未提交的事务。</summary>
internal sealed class CommandLockBehavior<T, R>(IServiceProvider services, CommandLockState state,
    IEnumerable<ICommandLockPolicy<T>> policies) : ICommandBehavior<T, R> where T : ICommand<R>
{
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var consumer = services.GetService<ConsumerExecution>();
        if (services.GetService<IDispatcher>() is Dispatcher { Nested: true } || state.Active ||
            manager?.Current != null && consumer?.ProtectCommands != true || policies.SingleOrDefault() is not { } policy)
            return await next(ct);
        var rule = policy.Describe(request);
        var provider = services.GetProvider<IDistributedLock>(rule.Provider);
        if (manager?.Current is { } unit)
        {
            var key = rule.Key(services.GetService<IOperationScope>()?.Key ?? "single");
            if (!consumer!.Locks.Add(key)) return await next(ct);
            var retained = await provider.TryAcquireAsync(rule, ct) ?? throw new LockUnavailableException();
            var loss = retained.Lost.Register(() => unit.MarkRollbackOnly(new OperationCanceledException("消费执行期间失锁。")));
            unit.OnFinished(async _ =>
            {
                await loss.DisposeAsync();
                await retained.DisposeAsync();
            });
            using var token = CancellationTokenSource.CreateLinkedTokenSource(ct, retained.Lost);
            return await next(token.Token);
        }
        await using var lease = await provider.TryAcquireAsync(rule, ct) ?? throw new LockUnavailableException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        using var registration = lease.Lost.Register(() =>
            manager?.Current?.MarkRollbackOnly(new OperationCanceledException("执行期间失去资源锁。")));
        state.Active = true;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await next(linked.Token);
        }
        finally
        {
            state.Active = false;
        }
    }
}

/// <summary>在验证、幂等之后和事务之前登记一次命令锁管线。</summary>
public static class LockExtensions
{
    public static INexDddBuilder AddCommandLock<T, TPolicy>(this INexDddBuilder builder)
        where TPolicy : class, ICommandLockPolicy<T>
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(UnitOfWorkBehavior<,>)))
            throw new InvalidOperationException("命令锁应先于工作单元注册。");
        if (!builder.Services.Any(d => d.ServiceType == typeof(CommandLockState)))
        {
            builder.Services.AddScoped<CommandLockState>();
            builder.AddCommandBehavior(typeof(CommandLockBehavior<,>));
        }
        return builder.AddProvider<ICommandLockPolicy<T>, TPolicy>();
    }
}
