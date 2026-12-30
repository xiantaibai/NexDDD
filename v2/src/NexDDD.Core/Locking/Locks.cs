using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Locking;

/// <summary>由业务选择独立于幂等键的受保护资源和租期，标识在租户内唯一。</summary>
/// <param name="Operation">稳定的业务操作名称，用于区分不同用例。</param>
/// <param name="Resource">需要在租户及操作范围内互斥的业务资源标识。</param>
/// <param name="Lease">资源租期，范围为一百毫秒到一天。</param>
/// <param name="Provider">可选提供程序名称，空值使用默认实现。</param>
public sealed record LockRule(string Operation, string Resource, TimeSpan Lease, string? Provider = null)
{
    /// <summary>校验分区、操作、资源和租期，租期须在一百毫秒到一天之间，再生成稳定资源锁键。</summary>
    /// <param name="scope">已经核实的租户或操作分区键。</param>
    /// <returns>当前操作分区内唯一定位受保护资源的稳定锁键。</returns>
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
/// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
public interface ICommandLockPolicy<in T>
{
    /// <summary>从业务命令选择受保护资源、租期和提供程序，资源键应表达互斥对象而非重复请求。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <returns>本次命令需要互斥的资源、租期及提供程序选择。</returns>
    LockRule Describe(T request);
}

/// <summary>在执行权丢失时发送取消信号，释放时只能移除自己的租约。</summary>
public interface ILockLease : IAsyncDisposable
{
    /// <summary>租约失效时触发的取消信号，调用方应停止工作并否决尚未提交的事务。</summary>
    CancellationToken Lost { get; }
}

/// <summary>为命令、后台任务和独立调用提供立即尝试获取的分布式租约。</summary>
public interface IDistributedLock
{
    /// <summary>立即尝试取得资源租约，竞争失败返回空值；调用方负责观察失锁信号并释放成功取得的租约。</summary>
    /// <param name="rule">由业务策略选定的资源、租期和提供程序描述。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>成功取得的租约，资源已被占用时为空。</returns>
    Task<ILockLease?> TryAcquireAsync(LockRule rule, CancellationToken ct = default);
}

/// <summary>受保护的业务资源已被其他执行者占用。</summary>
public sealed class LockUnavailableException() : Exception("操作资源正在使用。");

/// <summary>在同一分发作用域抑制嵌套命令重复获取资源。</summary>
internal sealed class CommandLockState
{
    /// <summary>当前分发作用域是否已由外层命令取得租约，供嵌套命令避免重复申请。</summary>
    public bool Active { get; set; }

    /// <summary>外层事务内持有的资源和对应失锁信号，仅在实际获得租约后登记。</summary>
    internal Dictionary<(string? Provider, string Key), CancellationToken> Retained { get; } = [];
}

/// <summary>在工作单元外持有租约，失锁时请求取消并否决尚未提交的事务。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="state">供嵌套命令复用的当前锁状态。</param>
/// <param name="policies">当前命令的业务保护策略，实际操作应只有一个匹配策略。</param>
/// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
/// <typeparam name="R">业务处理返回的结果类型。</typeparam>
internal sealed class CommandLockBehavior<T, R>(IServiceProvider services, CommandLockState state,
    IEnumerable<ICommandLockPolicy<T>> policies) : ICommandBehavior<T, R> where T : ICommand<R>
{
    /// <summary>在事务外取得资源锁并联动失锁取消；受保护消费中的租约保留到外层事务结束，嵌套命令避免重复获取。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>在租约保护下完成后续管线得到的业务结果。</returns>
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var execution = services.GetRequiredService<CommandExecution>();
        if (execution.Nested || state.Active ||
            manager?.Current != null && !execution.ProtectCommands || policies.SingleOrDefault() is not { } policy)
            return await next(ct);
        var rule = policy.Describe(request);
        var provider = services.GetProvider<IDistributedLock>(rule.Provider);
        if (manager?.Current is { } unit)
        {
            var key = rule.Key(services.GetService<IOperationScope>()?.Key ?? "single");
            if (!state.Retained.TryGetValue((rule.Provider, key), out var lost))
            {
                var retained = await provider.TryAcquireAsync(rule, ct) ?? throw new LockUnavailableException();
                lost = retained.Lost;
                var loss = lost.Register(() => unit.Veto(new OperationCanceledException("消费执行期间失锁。")));
                // 在结束回调登记成功后才复用租约。失败时仍由当前命令释放，避免后续命令误用。
                try
                {
                    unit.OnFinished(async _ =>
                    {
                        state.Retained.Remove((rule.Provider, key));
                        await loss.DisposeAsync();
                        await retained.DisposeAsync();
                    });
                }
                catch
                {
                    await loss.DisposeAsync();
                    await retained.DisposeAsync();
                    throw;
                }
                state.Retained.Add((rule.Provider, key), lost);
            }
            using var token = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
            token.Token.ThrowIfCancellationRequested();
            return await next(token.Token);
        }
        await using var lease = await provider.TryAcquireAsync(rule, ct) ?? throw new LockUnavailableException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        // 同时请求取消与否决提交，防止处理器忽略取消后仍提交本地变更。
        using var registration = lease.Lost.Register(() =>
            manager?.Current.Veto(new OperationCanceledException("执行期间失去资源锁。")));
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
    /// <summary>选择高竞争命令，在本机按操作范围和资源排队。数据库并发校验和跨节点保护仍由应用独立配置。</summary>
    /// <typeparam name="T">执行写入的具体命令类型，重复配置同一命令会被拒绝。</typeparam>
    /// <param name="builder">当前宿主的框架注册入口。</param>
    /// <param name="resourceKey">并发安全的资源键选择器，不可捕获请求作用域对象，返回值不能是空白字符串。</param>
    /// <param name="maxWaiting">每个资源允许的额外等待数，默认六十四，零表示忙时立即拒绝，不含正在执行的请求。</param>
    /// <returns>可继续登记锁、事务和其他模块的构建器。</returns>
    public static INexDddBuilder AddCommandQueue<T>(this INexDddBuilder builder,
        Func<T, string> resourceKey, int maxWaiting = 64) =>
        RegisterQueue(builder, resourceKey, maxWaiting, null);

    /// <summary>为热点资源同时限制等待人数和单次排队时长。超时返回资源忙，已取得许可的业务仍使用原取消信号。</summary>
    /// <typeparam name="T">当前宿主中仅注册一次队列的具体命令。</typeparam>
    /// <param name="builder">当前宿主的框架注册入口。</param>
    /// <param name="resourceKey">按业务资源分组的线程安全选择器，不能捕获请求服务或返回空白键。</param>
    /// <param name="maxWaiting">执行者之外允许等待的人数，非负，零表示忙时立即拒绝。</param>
    /// <param name="maxWait">只对本机排队生效，取值为一至 2147483647 毫秒，越界时在注册阶段报错。</param>
    /// <returns>已登记队列的构建器，重复配置或命令无效时拒绝注册。</returns>
    public static INexDddBuilder AddCommandQueue<T>(this INexDddBuilder builder,
        Func<T, string> resourceKey, int maxWaiting, TimeSpan maxWait)
    {
        if (maxWait < TimeSpan.FromMilliseconds(1) || maxWait > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(maxWait));
        return RegisterQueue(builder, resourceKey, maxWaiting, maxWait);
    }

    /// <summary>共用命令类型检查和管线注册，确保每类命令在同一宿主只使用一份资源队列。</summary>
    /// <typeparam name="T">需要排队的具体命令。</typeparam>
    /// <param name="builder">用于登记队列及其行为的构建器。</param>
    /// <param name="resourceKey">生成资源键的共享委托。</param>
    /// <param name="maxWaiting">非负等待人数上限。</param>
    /// <param name="maxWait">可选本机等待时限，空值表示由调用者控制取消。</param>
    /// <returns>原构建器，重复注册或参数无效时抛出异常。</returns>
    private static INexDddBuilder RegisterQueue<T>(INexDddBuilder builder, Func<T, string> resourceKey,
        int maxWaiting, TimeSpan? maxWait)
    {
        ArgumentNullException.ThrowIfNull(resourceKey);
        ArgumentOutOfRangeException.ThrowIfNegative(maxWaiting);
        if (typeof(T).IsAbstract || !typeof(T).GetInterfaces().Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>)))
            throw new ArgumentException($"请为实现 ICommand<TResult> 的具体命令配置排队，当前类型为 {typeof(T)}。");
        if (builder.Services.Any(d => d.ServiceType == typeof(CommandQueue<T>)))
            throw new InvalidOperationException($"命令 {typeof(T)} 已配置本机队列，请只调用一次 AddCommandQueue。");
        if (!builder.Services.Any(d => d.ServiceType == typeof(CommandQueueBehavior<,>)))
            builder.AddCommandBehavior(typeof(CommandQueueBehavior<,>));
        builder.Services.AddSingleton(new CommandQueue<T>(resourceKey, maxWaiting, maxWait));
        return builder;
    }

    /// <summary>为命令登记锁策略并启用一次锁管线，要求至少存在一个锁提供程序，保持锁在工作单元外。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
    /// <typeparam name="TPolicy">当前命令对应的业务保护策略类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddCommandLock<T, TPolicy>(this INexDddBuilder builder)
        where TPolicy : class, ICommandLockPolicy<T>
    {
        if (!builder.Services.Any(d => d.ServiceType == typeof(CommandLockState)))
        {
            builder.Services.AddScoped<CommandLockState>();
            builder.AddCommandBehavior(typeof(CommandLockBehavior<,>));
        }
        return builder.RequireAnyProvider<IDistributedLock>("AddRedisLock 或自定义锁").AddProvider<ICommandLockPolicy<T>, TPolicy>();
    }
}
