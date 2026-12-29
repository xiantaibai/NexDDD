using NexDDD.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Auditing;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>按容器记录可选服务的注册信息，不解析或持有任何作用域对象。</summary>
/// <param name="subscriptions">仅来自当前容器的订阅元数据，按注册顺序一次分组。</param>
/// <param name="requests">当前容器登记的命令和查询计划，解析时不构造业务处理器。</param>
/// <param name="catalog">容器的注册目录，不提供目录时沿用完整解析路径。</param>
/// <param name="policy">当前容器显式配置的事件命令检测参数，省略时采用默认策略。</param>
/// <param name="handlers">本宿主的契约目录，用于区分没有订阅者和仅登记了服务的事件。</param>
internal sealed class DispatchFeatures(IEnumerable<EventSubscription> subscriptions, IEnumerable<RequestPlan> requests,
    IServiceProviderIsService? catalog = null, EventCommandPolicy? policy = null, RegistrationCatalog? handlers = null)
{
    private readonly RegistrationCatalog? _incomplete = handlers is { HasMissingHandlers: true } ? handlers : null;
    private readonly Dictionary<(Type, Type), RequestPlan> _requests = requests
        .ToDictionary(static plan => (plan.RequestType, plan.Contract));

    /// <summary>复用当前容器的分发计划，跨作用域只共享委托和类型。查找失败由调用方报告注册错误。</summary>
    /// <typeparam name="TContract">包含读写入口和业务结果的封闭契约。</typeparam>
    /// <typeparam name="T">处理器的返回值类型。</typeparam>
    /// <param name="type">请求的实际类型。</param>
    /// <returns>精确匹配的强类型计划，未登记时为空。</returns>
    internal RequestPlan<TContract, T>? Find<TContract, T>(Type type) =>
        _requests.TryGetValue((type, typeof(TContract)), out var plan) ? (RequestPlan<TContract, T>)plan : null;

    // 分组仅包含不可变的类型和委托。解析处理器仍发生在每次调用所在的作用域内。
    private readonly Dictionary<Type, EventSubscription[]> _events = subscriptions
        .GroupBy(static entry => entry.Event)
        .ToDictionary(static group => group.Key, static group => group.ToArray());

    /// <summary>按事件实际类型查找当前容器的顺序订阅计划，未注册的类型不写入缓存。</summary>
    /// <param name="type">待分发领域事件的运行时类型。</param>
    /// <returns>供分发器只读遍历的计划，无订阅时返回共享空数组。</returns>
    internal EventSubscription[] Subscriptions(Type type)
    {
        _incomplete?.Validate(type);
        return _events.TryGetValue(type, out var entries) ? entries : [];
    }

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
