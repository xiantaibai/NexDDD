using Microsoft.Extensions.DependencyInjection;
using NexDDD.Auditing;
using NexDDD.Diagnostics;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>通过构建期登记的强类型委托分发请求，容器间不共享注册状态。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="events">当前作用域的领域事件收集队列。</param>
/// <param name="features">当前容器的可选服务注册信息。</param>
internal sealed class Dispatcher(IServiceProvider services, DomainEventQueue events, DispatchFeatures features) : IDispatcher
{
    /// <summary>由作用域内唯一分发器持有，按需创建。纯查询无需分配写入上下文。</summary>
    internal CommandExecution Execution
    {
        get
        {
            if (_execution is { } current) return current;
            var created = new CommandExecution(features);
            return Interlocked.CompareExchange(ref _execution, created, null) ?? created;
        }
    }
    private CommandExecution? _execution;
    // 同一作用域连续分发同一契约时，只复用不可变计划；不同请求或入口类型仍由容器查找。
    private volatile object? _lastPlan;

    /// <summary>将命令交给统一执行入口并包裹操作诊断与审计，无返回命令复用相同的结果管线。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>完成当前命令管线的业务结果，嵌套调用不单独提交。</returns>
    public Task SendAsync(ICommand command, CancellationToken ct = default) => SendAsync<Unit>(command, ct);

    /// <summary>将命令交给统一执行入口并包裹操作诊断与审计，无返回命令复用相同的结果管线。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>完成当前命令管线的业务结果，嵌套调用不单独提交。</returns>
    public Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Complete(DispatchCommand(command, ct));
    }

    /// <summary>从解析审计接收方到审计写入完成都独占作用域，拒绝的并发命令不会接触正在使用的服务。</summary>
    /// <typeparam name="T">业务命令结果类型。</typeparam>
    /// <param name="command">已检查非空的命令。</param>
    /// <param name="ct">传给业务和管线的取消信号，清理及审计不依赖它。</param>
    /// <returns>完成业务、事件和可选审计后的结果任务。</returns>
    private async ValueTask<Task<T>> DispatchCommand<T>(ICommand<T> command, CancellationToken ct)
    {
        var execution = Execution;
        var frame = execution.Enter();
        try
        {
            IEnumerable<IOperationAuditStore>? stores = null;
            if (!features.HasAudit && !features.HasSelection && !NexDiagnostics.IsEnabled)
            {
                // 宿主也可以显式注册整个集合。仅在确认没有接收方时跳过审计。
                try
                {
                    stores = services.GetServices<IOperationAuditStore>();
                }
                catch (Exception)
                {
                    // 交给完整审计路径处理解析失败，避免诊断服务阻断业务。
                }
                if (stores is IOperationAuditStore[] { Length: 0 })
                    return await ExecuteCommand(command, ct);
            }
            var audited = Operations.RunAsync<ICommand<T>, T>(services, this, command, true, ct,
                static (dispatcher, input, token) => Complete(dispatcher.ExecuteCommand(input, token)), stores);
            await audited;
            return audited;
        }
        finally { execution.Leave(frame); }
    }

    /// <summary>异步入口保留上下文隔离。等待处理器和事件全部成功后交还原任务，避免同步命令重复包装结果。</summary>
    /// <typeparam name="T">命令返回值类型。</typeparam>
    /// <param name="command">当前业务命令。</param>
    /// <param name="ct">处理器和事件分发共享的取消信号。</param>
    /// <returns>已经成功完成的原始任务，失败或取消由外层等待传递。</returns>
    private async ValueTask<Task<T>> ExecuteCommand<T>(ICommand<T> command, CancellationToken ct)
    {
        var execution = Execution;
        IUnitOfWorkManager? manager = null;
        var outer = execution.BeginCommand(command.GetType());
        try
        {
            manager = features.HasUnitOfWork ? services.GetService<IUnitOfWorkManager>() : null;
            ct.ThrowIfCancellationRequested();
            execution.CheckCommand(command.GetType(), services);
            var result = await Run<ICommand<T>, T>(command, ct);
            await result;
            if (outer && manager is null)
            {
                // 空队列也必须保留排空入口的取消检查，处理器可能在返回之前取消。
                ct.ThrowIfCancellationRequested();
                if (events.RequiresDrain)
                    await events.DrainAsync(this, ct);
            }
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
            execution.EndCommand();
            if (outer && manager?.Current is null && events.RequiresDrain)
                events.Clear();
        }
    }

    /// <summary>以查询类别进入统一执行入口，包裹查询诊断及按需选择的普通审计。</summary>
    /// <param name="query">表达只读意图的查询。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>当前查询处理器经查询管线返回的结果。</returns>
    public Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!features.HasSelection && !NexDiagnostics.IsEnabled)
            return QueryCore(query, ct);
        return Operations.RunAsync<IQuery<T>, T>(services, this, query, false, ct,
            static (dispatcher, input, token) => dispatcher.QueryCore(input, token));
    }

    /// <summary>在无需采集审计和诊断的查询中保留异步边界，避免同步异常或上下文变更泄露至调用方。</summary>
    /// <typeparam name="T">查询结果类型。</typeparam>
    /// <param name="query">当前只读请求。</param>
    /// <param name="ct">传递给授权、管线和处理器的取消信号。</param>
    /// <returns>查询结果，异常和取消均由任务传递。</returns>
    private Task<T> QueryCore<T>(IQuery<T> query, CancellationToken ct) => Complete(StartQuery(query, ct));

    /// <summary>将查询入口同步发生的配置错误和权限检查失败保留在异步边界内。</summary>
    /// <typeparam name="T">查询返回值类型。</typeparam>
    /// <param name="query">传给已登记处理器的查询。</param>
    /// <param name="ct">查询取消信号。</param>
    /// <returns>授权完成后交给调用方等待的原始查询任务。</returns>
    private async ValueTask<Task<T>> StartQuery<T>(IQuery<T> query, CancellationToken ct) =>
        await Run<IQuery<T>, T>(query, ct);

    /// <summary>同步完成时直接复用结果任务，仅挂起或失败时需要转换外层等待。</summary>
    /// <typeparam name="T">业务调用结果类型。</typeparam>
    /// <param name="operation">分发入口产生的等待对象，只消费一次。</param>
    /// <returns>最终业务结果，保留异常及取消。</returns>
    private static Task<T> Complete<T>(ValueTask<Task<T>> operation) =>
        operation.IsCompletedSuccessfully ? operation.Result : operation.AsTask().Unwrap();

    /// <summary>根据实际请求类型与读写标记定位已登记委托，执行前检查请求和取消状态。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <typeparam name="TContract">命令或查询契约，用于区分同一类型的读写入口。</typeparam>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>已登记的强类型请求委托生成的处理结果。</returns>
    private ValueTask<Task<T>> Run<TContract, T>(TContract request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var type = request!.GetType();
        if (_lastPlan is not RequestPlan<TContract, T> plan || plan.RequestType != type)
            _lastPlan = plan = services.GetKeyedService<RequestPlan<TContract, T>>(type)
                ?? throw new InvalidOperationException($"NEX1001 未注册{(request is IQuery<T> && typeof(TContract) == typeof(IQuery<T>) ? "查询" : "命令")}处理器，" +
                    $"请求类型 {type.FullName}，返回类型 {typeof(T).FullName}。请使用 AddHandler 显式注册，或通过 AddHandlersFrom 扫描处理器所在程序集。");
        return plan.Invoke(services, request, ct);
    }

    /// <summary>按注册顺序逐个等待领域事件订阅者，任一失败或取消立即停止后续处理。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public async Task DispatchAsync(IDomainEvent item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        var execution = Execution;
        var frame = execution.Enter();
        try
        {
            var type = item.GetType();
            var previous = execution.BeginEvent(type);
            try
            {
                foreach (var subscription in services.GetKeyedServices<EventSubscription>(type))
                {
                    ct.ThrowIfCancellationRequested();
                    var root = execution.SelectHandler(subscription.Handler);
                    using var trace = features.Policy.TraceHandlers ? NexDiagnostics.Begin("domain.event.handler") : null;
                    trace?.DescribeHandler(root, type, subscription.Handler);
                    await subscription.Invoke(services, item, ct);
                    trace?.Succeed();
                }
            }
            finally { execution.EndEvent(previous); }
        }
        catch (Exception ex)
        {
            if (features.HasUnitOfWork)
                services.GetService<IUnitOfWorkManager>()?.Current?.MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            execution.Leave(frame);
        }
    }
}
