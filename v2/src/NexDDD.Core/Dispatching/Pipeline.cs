using NexDDD.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Authorization;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Locking;

namespace NexDDD.Dispatching;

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
/// <param name="Event">精确匹配的事件类型，不把基类订阅者隐式加入子类分发。</param>
/// <param name="Handler">订阅者的具体实现类型。</param>
/// <param name="Invoke">在调用作用域内执行订阅者的委托。</param>
internal sealed record EventSubscription(Type Event, Type Handler, EventInvoker Invoke);

/// <summary>为容器的只读计划表提供索引，允许同一请求按不同入口及返回类型独立登记。</summary>
/// <param name="RequestType">业务请求的运行时类型。</param>
/// <param name="Contract">包含结果类型的封闭命令或查询契约。</param>
/// <param name="Behaviors">首次启动校验或授权后才展开行为，空值代表无行为。</param>
internal abstract record RequestPlan(Type RequestType, Type Contract, Lazy<Type[]>? Behaviors);

/// <summary>把请求的实际类型与无状态调用委托共同保存，读写类别和返回类型由泛型契约区分。</summary>
/// <typeparam name="TContract">命令或查询的入口接口。</typeparam>
/// <typeparam name="T">业务结果类型。</typeparam>
/// <param name="RequestType">本计划对应的具体请求类型。</param>
/// <param name="Invoke">按当前作用域执行授权和业务逻辑的委托。</param>
/// <param name="Behaviors">与调用委托共享同一份只读行为类型列表。</param>
internal sealed record RequestPlan<TContract, T>(Type RequestType, Lazy<Type[]>? Behaviors, RequestInvoker<TContract, T> Invoke)
    : RequestPlan(RequestType, typeof(TContract), Behaviors);

/// <summary>将运行时请求绑定到登记的命令或查询处理器。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="request">待处理的业务请求。</param>
/// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
/// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
/// <returns>授权完成后取得处理器或管线原有的结果任务，由分发器等待业务完成。</returns>
/// <typeparam name="TContract">入口接口，在服务类型中区分命令和查询，避免每次装箱组合键。</typeparam>
internal delegate ValueTask<Task<T>> RequestInvoker<TContract, T>(IServiceProvider services, TContract request, CancellationToken ct);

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
            // 只在创建计划时检查一次，未选择排队的命令不会构造对应行为。
            .Where(step => step.Implementation != typeof(CommandQueueBehavior<,>) ||
                root.GetService<CommandQueue<TRequest>>() != null)
            .Select(step => step.Implementation)
            .Reverse().ToArray();
        // 开放泛型可能有约束。未经授权的调用不能先暴露某个行为的配置错误。
        var types = steps.Length == 0 ? null : new Lazy<Type[]>(() => steps
            .Select(Close)
            .Where(static type => typeof(IBehavior<TRequest, TResult>).IsAssignableFrom(type))
            .ToArray());

        // 封闭行为仅适用于匹配的请求；全局开放行为不满足约束时必须阻止启动，避免绕过保护。
        static Type Close(Type type)
        {
            if (!type.IsGenericTypeDefinition) return type;
            try
            {
                var closed = type.MakeGenericType(typeof(TRequest), typeof(TResult));
                if (typeof(IBehavior<TRequest, TResult>).IsAssignableFrom(closed)) return closed;
                throw new ArgumentException("行为的请求或结果类型不匹配。");
            }
            catch (ArgumentException cause)
            {
                throw NexDiagnostics.Failure("NEX1006", $"请求 {typeof(TRequest)} 的结果 {typeof(TResult)} 无法绑定行为 {type}。请检查泛型约束，或只为匹配的请求注册封闭行为类型。", cause);
            }
        }

        // 保留异步边界，使处理器内部的上下文变更不会影响外层事件、事务或审计。
        return new(typeof(TRequest), types, async (services, request, ct) =>
        {
            var authorization = PermissionGate<TRequest>.AuthorizeAsync(services, (TRequest)request!, ct);
            if (!authorization.IsCompletedSuccessfully) await authorization;
            return types is null || types.Value.Length == 0
                ? handler(services, request, ct) : Invoke(services, request, ct, types.Value);
        });

        // 仅复用类型列表，不能将行为实例或下一步中的请求数据带到另一次调用。
        Task<TResult> Invoke(IServiceProvider services, TContract request, CancellationToken ct, Type[] behaviors)
        {
            Func<CancellationToken, Task<TResult>> next = token => handler(services, request, token);
            // 最外层直接进入，只有被其他行为持有的后续步骤才需要分配委托。
            for (var index = 0; index < behaviors.Length - 1; index++)
            {
                var behavior = (IBehavior<TRequest, TResult>)services.GetRequiredService(behaviors[index]);
                var inner = next;
                next = token =>
                {
                    token.ThrowIfCancellationRequested();
                    return behavior.InvokeAsync((TRequest)request!, inner, token);
                };
            }
            var outer = (IBehavior<TRequest, TResult>)services.GetRequiredService(behaviors[^1]);
            ct.ThrowIfCancellationRequested();
            return outer.InvokeAsync((TRequest)request!, next, ct);
        }
    }
}
