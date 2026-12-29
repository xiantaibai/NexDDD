using NexDDD.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.DependencyInjection;

/// <summary>将一个处理器接口与实际生成计划的实现关联，供容器在不构造业务对象的情况下核对注册。</summary>
/// <param name="Contract">已登记的业务处理接口。</param>
/// <param name="Implementation">实际承接调用的业务类型。</param>
/// <param name="Alias">仅对普通多契约处理器记录接口转发描述，供启动时识别应用额外登记的装饰器。</param>
internal sealed record HandlerBinding(Type Contract, Type Implementation, ServiceDescriptor? Alias);

/// <summary>核对原生依赖注入登记和框架计划，按宿主保存无计划的处理器契约。</summary>
internal sealed class RegistrationCatalog
{
    private readonly Type[] _missing;
    private readonly Dictionary<Type, Type> _owners;

    /// <summary>只有混用原生注册且缺少计划的宿主才需要在分发时核对事件类型。</summary>
    internal bool HasMissingHandlers => _missing.Length != 0;
    private readonly (Type Contract, string Key)[] _named;

    /// <summary>容器目录不能枚举类型，只从服务集合提取候选名称，由当前容器确认存在性和计划归属。</summary>
    /// <param name="candidates">仅在建立目录时读取的契约候选，不保存集合或业务实例。</param>
    /// <param name="provider">当前宿主的根容器。</param>
    internal RegistrationCatalog(IServiceCollection candidates, IServiceProvider provider)
    {
        var catalog = provider.GetRequiredService<IServiceProviderIsKeyedService>();
        // 直接通过 AddKeyedScoped 登记的服务没有框架元数据，候选名称必须在当前容器中再次核实。
        _named = candidates.Where(d => d.ServiceKey is string)
            .Select(d => (d.ServiceType, (string)d.ServiceKey!))
            .Distinct().Where(pair => catalog.IsKeyedService(pair.ServiceType, pair.Item2)).ToArray();
        var bindings = provider.GetServices<HandlerBinding>().ToArray();
        var registered = bindings.Select(b => b.Contract).ToHashSet();
        var last = candidates.Where(d => !d.IsKeyedService && registered.Contains(d.ServiceType))
            .GroupBy(d => d.ServiceType).ToDictionary(group => group.Key, group => group.Last());
        // 只对框架生成且仍生效的接口转发走直达路径。宿主追加装饰器时必须按接口解析。
        _owners = bindings.Where(b => b.Alias != null && ReferenceEquals(last.GetValueOrDefault(b.Contract), b.Alias))
            .ToDictionary(b => b.Contract, b => b.Implementation);
        // 只用候选中的计划数识别混合登记，避免后建宿主追加的正常订阅被当成旧宿主的遗漏。
        var counts = candidates.Where(d => !d.IsKeyedService).Select(d => d.ImplementationInstance)
            .OfType<HandlerBinding>().GroupBy(b => b.Contract).ToDictionary(g => g.Key, g => g.Count());
        _missing = candidates.Where(d => !d.IsKeyedService).Select(d => d.ServiceType)
            .Where(IsHandler).GroupBy(t => t)
            .Where(group => catalog.IsService(group.Key) &&
                (!registered.Contains(group.Key) ||
                 group.Key.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>) && group.Count() > counts.GetValueOrDefault(group.Key)))
            .Select(group => group.Key).ToArray();
    }

    /// <summary>构建命令或查询计划时选定唯一的解析入口，执行时仍逐次使用当前作用域。</summary>
    /// <param name="contract">命令或查询处理器接口。</param>
    /// <returns>普通共享处理器的具体类型，其他情况保留原接口以尊重业务装饰。</returns>
    internal Type Owner(Type contract) => _owners.GetValueOrDefault(contract, contract);

    /// <summary>检查宿主直接登记的命名实现，不能按名称解析的注册不视为可选提供程序。</summary>
    /// <param name="contract">策略所需要的服务契约。</param>
    /// <returns>当前宿主至少有一个手动登记的命名候选时返回真。</returns>
    internal bool HasNamed(Type contract) => _named.Any(entry => entry.Contract == contract);

    /// <summary>只识别框架支持分发的三种接口，不把行为、策略和普通服务当成处理器。</summary>
    /// <param name="type">待检查的服务类型。</param>
    /// <returns>类型能参与命令、查询或本地事件分发时返回真。</returns>
    internal static bool IsHandler(Type type) => type.IsGenericType &&
        (type.GetGenericTypeDefinition() == typeof(ICommandHandler<,>) ||
         type.GetGenericTypeDefinition() == typeof(IQueryHandler<,>) ||
         type.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>));

    /// <summary>启动时检查全部契约，未启动校验的宿主在发布事件时仍能发现遗漏的订阅计划。</summary>
    /// <param name="eventType">仅检查对应事件，空值表示检查全部处理器。</param>
    internal void Validate(Type? eventType = null)
    {
        foreach (var contract in _missing)
            if (eventType == null || contract.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>) &&
                (contract.IsGenericTypeDefinition || contract.GenericTypeArguments[0] == eventType))
                throw NexDiagnostics.Failure("NEX1005", $"{contract} 只登记了服务，缺少分发计划。请改用 AddHandler<T>() 或 AddHandlersFrom(...)。");
    }
}

/// <summary>把事件接口调用送到容器持有的可释放订阅者，避免接口和具体类型重复释放同一资源。</summary>
/// <typeparam name="T">当前订阅处理的事件类型。</typeparam>
/// <param name="target">由当前作用域独占释放责任的订阅者。</param>
internal sealed class EventReference<T>(IDomainEventHandler<T> target) : IDomainEventHandler<T> where T : IDomainEvent
{
    /// <summary>向本作用域的具体订阅者转发事件，保留取消和失败语义。</summary>
    /// <param name="item">要处理的领域事件。</param>
    /// <param name="ct">调用方的取消信号。</param>
    /// <returns>原订阅者的处理任务。</returns>
    public Task HandleAsync(T item, CancellationToken ct) => target.HandleAsync(item, ct);
}
