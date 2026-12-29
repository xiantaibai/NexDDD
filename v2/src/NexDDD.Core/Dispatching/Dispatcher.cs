using Microsoft.Extensions.DependencyInjection;
using NexDDD.Auditing;
using NexDDD.Diagnostics;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>通过构建期登记的强类型委托分发请求，容器间不共享注册状态。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="features">当前容器的可选服务注册信息。</param>
internal sealed class Dispatcher(IServiceProvider services, DispatchFeatures features) : CommandExecution(features), IDispatcher
{
    // 只有取得独占权的命令才需要队列，纯查询和直接分发无需为它建立作用域缓存项。
    private DomainEventQueue? _events;
    // 同一作用域连续分发同一契约时，只复用不可变计划；切换类型后回到本容器的计划表。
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

    /// <summary>普通命令只进入一次异步边界。启用审计时，外层保留独占权，审计回调只执行业务部分。</summary>
    /// <typeparam name="T">业务命令结果类型。</typeparam>
    /// <param name="command">已检查非空的命令。</param>
    /// <param name="ct">向管线和事件传递的取消信号，清理及审计不依赖它。</param>
    /// <param name="insideAudit">仅由当前操作的审计回调传入，嵌套命令始终重新取得独占权。</param>
    /// <returns>完成业务、事件和可选审计后的原始任务。验证、取消和业务失败仍会否决所在事务。</returns>
    private async ValueTask<Task<T>> DispatchCommand<T>(ICommand<T> command, CancellationToken ct, bool insideAudit = false)
    {
        var frame = insideAudit ? default : Enter();
        try
        {
            if (!insideAudit && NeedsAudit(out var stores))
                return await Operations.RunAsync<ICommand<T>, T>(services, this, command, true, ct,
                    static (dispatcher, input, token) => dispatcher.DispatchCommand(input, token, insideAudit: true), stores);

            var events = _events ??= services.GetRequiredService<DomainEventQueue>();
            IUnitOfWorkManager? manager = null;
            var type = command.GetType();
            var outer = BeginCommand(type);
            try
            {
                manager = Features.HasUnitOfWork ? services.GetService<IUnitOfWorkManager>() : null;
                ct.ThrowIfCancellationRequested();
                if (!outer || InEvent) CheckCommand(type, services);
                var result = await Run<ICommand<T>, T>(command, ct);
                if (!result.IsCompletedSuccessfully) await result;
                if (outer && manager is null)
                {
                    // 处理器返回前可能触发取消，即便没有事件也要观察取消信号。
                    ct.ThrowIfCancellationRequested();
                    if (events.RequiresDrain) await events.DrainAsync(this, ct);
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
                EndCommand();
                if (outer && manager?.Current is null && events.RequiresDrain) events.Clear();
            }
        }
        finally
        {
            if (!insideAudit) Leave(frame);
        }
    }

    /// <summary>逐次判断动态诊断和显式审计集合，解析失败交给完整审计路径处理，避免阻断业务。</summary>
    /// <param name="stores">本次已解析的审计接收方，不能把它们缓存在作用域之间。</param>
    /// <returns>需要记录审计、度量或追踪时为真。</returns>
    private bool NeedsAudit(out IEnumerable<IOperationAuditStore>? stores)
    {
        stores = null;
        if (Features.HasAudit || Features.HasSelection || NexDiagnostics.IsEnabled) return true;
        try
        {
            stores = (IEnumerable<IOperationAuditStore>)services.GetRequiredService(typeof(IEnumerable<IOperationAuditStore>));
            return stores is not IOperationAuditStore[] { Length: 0 };
        }
        catch (Exception)
        {
            return true;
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
        if (!Features.HasSelection && !NexDiagnostics.IsEnabled)
            return Complete(StartQuery(query, ct));
        return Complete(Operations.RunAsync<IQuery<T>, T>(services, this, query, false, ct,
            static (dispatcher, input, token) => dispatcher.StartQuery(input, token)));
    }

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
            _lastPlan = plan = Features.Find<TContract, T>(type)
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
        var type = item.GetType();
        var subscriptions = Features.Subscriptions(type);
        // 即使没有订阅者，也要拒绝并发写入、检查递归深度和处理回滚。
        var frame = Enter(subscriptions.Length != 0 || Features.HasUnitOfWork);
        try
        {
            var previous = BeginEvent(type);
            try
            {
                if (!Features.Policy.TraceHandlers)
                {
                    foreach (var subscription in subscriptions)
                    {
                        ct.ThrowIfCancellationRequested();
                        SelectHandler(subscription.Handler);
                        var task = subscription.Invoke(services, item, ct);
                        if (!task.IsCompletedSuccessfully) await task;
                    }
                    return;
                }
                foreach (var subscription in subscriptions)
                {
                    ct.ThrowIfCancellationRequested();
                    var root = SelectHandler(subscription.Handler);
                    using var trace = NexDiagnostics.Begin("domain.event.handler");
                    trace.DescribeHandler(root, type, subscription.Handler);
                    await subscription.Invoke(services, item, ct);
                    trace.Succeed();
                }
            }
            finally { EndEvent(previous); }
        }
        catch (Exception ex)
        {
            if (Features.HasUnitOfWork)
                services.GetService<IUnitOfWorkManager>()?.Current?.MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            Leave(frame);
        }
    }
}
