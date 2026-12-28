using NexDDD.Auditing;
using NexDDD.Authorization;
using NexDDD.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>按容器记录可选服务的注册信息，不解析或持有任何作用域对象。</summary>
/// <param name="catalog">容器的注册目录，不提供目录时沿用完整解析路径。</param>
/// <param name="policy">当前容器显式配置的事件命令检测参数，省略时采用默认策略。</param>
internal sealed class DispatchFeatures(IServiceProviderIsService? catalog = null, EventCommandPolicy? policy = null)
{
    /// <summary>在根容器中保存不可变的检测策略，运行状态由各作用域独立维护。</summary>
    internal EventCommandPolicy Policy { get; } = policy ?? new(new DomainEventCommandOptions());

    /// <summary>存在事务管理器时必须逐次读取当前工作单元。</summary>
    internal bool HasUnitOfWork { get; } = catalog?.IsService(typeof(IUnitOfWorkManager)) ?? true;

    /// <summary>宿主提供选择器时，即使是查询也需逐次判断审计范围。</summary>
    internal bool HasSelection { get; } = catalog?.IsService(typeof(IAuditSelection)) ?? true;

    /// <summary>普通命令的审计信息是否可能被日志或存储接收。</summary>
    internal bool HasAudit { get; } = catalog is null || catalog.IsService(typeof(ILogger<OperationAudit>)) ||
        catalog.IsService(typeof(IOperationAuditStore));
}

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
                return SendCore(command, ct);
        }
        return Operations.RunAsync<ICommand<T>, T>(services, this, command, true, ct,
            static (dispatcher, input, token) => dispatcher.SendCore(input, token), stores);
    }

    /// <summary>跟踪命令嵌套深度，失败时否决当前工作单元；无工作单元时由最外层排空领域事件。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>处理器经管线返回的结果；无工作单元时还须完成外层事件排空。</returns>
    private async Task<T> SendCore<T>(ICommand<T> command, CancellationToken ct)
    {
        var execution = Execution;
        var parent = execution.Enter();
        IUnitOfWorkManager? manager = null;
        var outer = execution.BeginCommand(command.GetType());
        try
        {
            manager = features.HasUnitOfWork ? services.GetService<IUnitOfWorkManager>() : null;
            ct.ThrowIfCancellationRequested();
            execution.CheckCommand(command.GetType(), services);
            var result = await Run<ICommand<T>, T>(command, ct);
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
            try
            {
                if (outer && manager?.Current is null && events.RequiresDrain)
                    events.Clear();
            }
            finally { execution.Leave(parent); }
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
        var parent = execution.Enter();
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
            execution.Leave(parent);
        }
    }
}

/// <summary>复制注册时的选项，防止调用方后续修改选项对象改变运行中的请求。</summary>
/// <param name="options">已验证的本容器配置。</param>
internal sealed class EventCommandPolicy(DomainEventCommandOptions options)
{
    /// <summary>允许、告警或拒绝事件中发起的命令。</summary>
    internal EventCommandDetection Detection { get; } = options.Detection;
    /// <summary>是否逐订阅者记录追踪阶段。</summary>
    internal bool TraceHandlers { get; } = options.TraceHandlers;
    /// <summary>单类调用的递归层数上限。</summary>
    internal int MaxDepth { get; } = options.MaxDepth;
    /// <summary>防止单次操作中事件命令无限扩展的数量上限。</summary>
    internal int MaxCommandsPerRoot { get; } = options.MaxCommandsPerRoot;
}

/// <summary>把订阅者的实现类型和无状态调用委托一起保存，避免为诊断重复解析处理器。</summary>
/// <param name="Handler">订阅者的具体实现类型。</param>
/// <param name="Invoke">在调用作用域内执行订阅者的委托。</param>
internal sealed record EventSubscription(Type Handler, EventInvoker Invoke);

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
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="item">待登记、分发或处理的业务对象。</param>
/// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
/// <returns>表示本次异步处理完成的任务。</returns>
internal delegate Task EventInvoker(IServiceProvider services, IDomainEvent item, CancellationToken ct);

/// <summary>保留通用、写入、读取行为的相对顺序与适用范围。</summary>
/// <param name="Implementation">管线行为的实现类型，可为双参数开放泛型。</param>
/// <param name="Write">真表示命令专用，假表示查询专用，空值表示通用行为。</param>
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
