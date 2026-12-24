using NexDDD.Auditing;
using NexDDD.Authorization;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>通过构建期登记的强类型委托分发请求，容器间不共享注册状态。</summary>
internal sealed class Dispatcher(IServiceProvider services, DomainEventQueue events) : IDispatcher
{
    // 同一作用域连续分发同一契约时，只复用不可变计划；不同请求或入口类型仍由容器查找。
    private volatile object? _lastPlan;
    private int _depth;
    internal bool ExecutingCommand => _depth > 0;
    internal bool Nested => _depth > 1;

    public Task SendAsync(ICommand command, CancellationToken ct = default) => SendAsync<Unit>(command, ct);

    public Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default) =>
        Operations.RunAsync(services, command.GetType(), true, () => SendCore(command, ct));

    private async Task<T> SendCore<T>(ICommand<T> command, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var outer = _depth++ == 0;
        try
        {
            var result = await Run<ICommand<T>, T>(command, ct);
            if (outer && manager is null)
                await events.DrainAsync(this, ct);
            return result;
        }
        catch (Exception ex)
        {
            // 验证或授权行为也可能在进入内层工作单元行为前失败。
            manager?.Current?.MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            if (--_depth == 0 && manager?.Current is null)
                events.Clear();
        }
    }

    public Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default) =>
        Operations.RunAsync(services, query.GetType(), false, () => QueryCore(query, ct));

    /// <summary>在无需采集审计和诊断的查询中保留异步边界，避免同步异常或上下文变更泄露至调用方。</summary>
    /// <typeparam name="T">查询结果类型。</typeparam>
    /// <param name="query">当前只读请求。</param>
    /// <param name="ct">传递给授权、管线和处理器的取消信号。</param>
    /// <returns>查询结果，异常和取消均由任务传递。</returns>
    private async Task<T> QueryCore<T>(IQuery<T> query, CancellationToken ct) =>
        await Run<IQuery<T>, T>(query, ct);

    /// <summary>根据实际请求类型与读写标记定位已登记委托，执行前检查请求和取消状态。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <typeparam name="TContract">命令或查询契约，用于区分同一类型的读写入口。</typeparam>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>已登记的强类型请求委托生成的处理结果。</returns>
    private ValueTask<T> Run<TContract, T>(TContract request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var type = request!.GetType();
        if (_lastPlan is not RequestPlan<TContract, T> plan || plan.RequestType != type)
            _lastPlan = plan = services.GetRequiredKeyedService<RequestPlan<TContract, T>>(type);
        return plan.Invoke(services, request, ct);
    }

    public async Task DispatchAsync(IDomainEvent item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        foreach (var invoke in services.GetKeyedServices<EventInvoker>(item.GetType()))
        {
            ct.ThrowIfCancellationRequested();
            await invoke(services, item, ct);
        }
    }
}

/// <summary>把请求的实际类型与无状态调用委托共同保存，读写类别和返回类型由泛型契约区分。</summary>
/// <typeparam name="TContract">命令或查询的入口接口。</typeparam>
/// <typeparam name="T">业务结果类型。</typeparam>
/// <param name="RequestType">本计划对应的具体请求类型。</param>
/// <param name="Invoke">按当前作用域执行授权和业务逻辑的委托。</param>
internal sealed record RequestPlan<TContract, T>(Type RequestType, RequestInvoker<TContract, T> Invoke);

/// <summary>将运行时请求绑定到登记的命令或查询处理器。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="request">待处理的业务请求。</param>
/// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
/// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
/// <returns>已登记的命令或查询处理器经管线生成的结果。</returns>
/// <typeparam name="TContract">入口接口，在服务类型中区分命令和查询，避免每次装箱组合键。</typeparam>
internal delegate ValueTask<T> RequestInvoker<TContract, T>(IServiceProvider services, TContract request, CancellationToken ct);

/// <summary>按实际事件类型调用单一订阅者。</summary>
internal delegate Task EventInvoker(IServiceProvider services, IDomainEvent item, CancellationToken ct);

/// <summary>保留通用、写入、读取行为的相对顺序与适用范围。</summary>
internal sealed record BehaviorRegistration(Type Implementation, bool? Write);

/// <summary>按容器和请求契约预选管线类型，调用时才解析当前作用域中的行为和处理器。</summary>
internal static class Pipeline
{
    /// <summary>首次授权通过后闭合适用的泛型行为，按由内向外的顺序保存类型，不捕获根容器或作用域对象。</summary>
    /// <param name="root">仅用于读取此容器内的单例注册元数据。</param>
    /// <param name="write">命令入口为真，查询入口为假。</param>
    /// <param name="handler">使用调用方作用域解析业务处理器的无状态委托。</param>
    /// <typeparam name="TRequest">实际请求类型。</typeparam>
    /// <typeparam name="TContract">命令或查询入口契约。</typeparam>
    /// <typeparam name="TResult">处理器返回的业务类型。</typeparam>
    /// <returns>每次调用都先鉴权，再按注册顺序进入管线的委托。</returns>
    internal static RequestPlan<TContract, TResult> Create<TRequest, TContract, TResult>(
        IServiceProvider root, bool write, Func<IServiceProvider, TContract, CancellationToken, Task<TResult>> handler) where TRequest : TContract
    {
        var steps = root.GetServices<BehaviorRegistration>()
            .Where(step => !step.Write.HasValue || step.Write == write)
            .Select(step => step.Implementation)
            .Reverse().ToArray();
        // 开放泛型可能有约束。未经授权的调用不能先暴露某个行为的配置错误。
        var types = steps.Length == 0 ? null : new Lazy<Type[]>(() => steps
            .Select(static type => type.IsGenericTypeDefinition
                ? type.MakeGenericType(typeof(TRequest), typeof(TResult)) : type)
            .Where(static type => typeof(IBehavior<TRequest, TResult>).IsAssignableFrom(type))
            .ToArray());

        // 保留异步边界，使处理器内部的上下文变更不会影响外层事件、事务或审计。
        return new(typeof(TRequest), async (services, request, ct) =>
        {
            await PermissionGate<TRequest>.AuthorizeAsync(services, (TRequest)request!, ct);
            return await (types is null || types.Value.Length == 0
                ? handler(services, request, ct) : Invoke(services, request, ct, types.Value));
        });

        // 仅复用类型列表，不能将行为实例或下一步中的请求数据带到另一次调用。
        Task<TResult> Invoke(IServiceProvider services, TContract request, CancellationToken ct, Type[] behaviors)
        {
            Func<CancellationToken, Task<TResult>> next = token => handler(services, request, token);
            foreach (var type in behaviors)
            {
                var behavior = (IBehavior<TRequest, TResult>)services.GetRequiredService(type);
                var inner = next;
                next = token =>
                {
                    token.ThrowIfCancellationRequested();
                    return behavior.InvokeAsync((TRequest)request!, inner, token);
                };
            }
            return next(ct);
        }
    }
}
