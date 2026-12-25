using NexDDD.Diagnostics;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.UnitOfWork;

namespace NexDDD.Integration;

/// <summary>标识应用显式向外部发布的事实，不将本地域事件自动广播。</summary>
public interface IIntegrationEvent;

/// <summary>为外部契约固定名称和版本，避免依赖实现类名。</summary>
/// <param name="name">非空的稳定事件名称，仅允许字母、数字、点、连字符和下划线。</param>
/// <param name="version">大于零的事件契约版本。</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class EventContractAttribute(string name, int version) : Attribute
{
    /// <summary>稳定的事件契约名称，仅允许字母、数字、点、连字符和下划线。</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) && name.All(c =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? name : throw new ArgumentException("事件名称无效。");
    /// <summary>大于零的契约版本，不兼容的消息内容应使用新版本。</summary>
    public int Version { get; } = version > 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
    /// <summary>由名称和版本组合的主题，发布与订阅依此匹配。</summary>
    public string Topic => $"{Name}.v{Version}";

    /// <summary>读取并缓存指定事件类型的名称与版本声明，缺失契约特性时拒绝发布或订阅。</summary>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>事件类型上已经校验并缓存的名称与版本声明。</returns>
    public static EventContractAttribute For<T>() where T : IIntegrationEvent =>
        Contract<T>.Value ?? throw new InvalidOperationException("集成事件需要声明名称和版本。");

    /// <summary>为每个不可变事件契约保留一次特性查找结果，不持有服务或租户状态。</summary>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    private static class Contract<T> where T : IIntegrationEvent
    {
        internal static readonly EventContractAttribute? Value = typeof(T).GetCustomAttribute<EventContractAttribute>();
    }
}

/// <summary>冻结消息标识、原始时间、契约和业务快照，区分公共信封和组件内部投递编号。</summary>
/// <param name="MessageId">逻辑消息的稳定标识，重投同一消息时保持不变。</param>
/// <param name="EventName">稳定的集成事件名称，不依赖实现类名。</param>
/// <param name="Version">大于零的集成事件契约版本。</param>
/// <param name="OccurredAt">业务事实原始发生的 UTC 时间点。</param>
/// <param name="Data">发布时冻结的业务内容快照。</param>
/// <param name="TenantId">消息所属租户，平台消息可为空，消费入口仍须核实归属。</param>
/// <param name="Source">由宿主显式配置的稳定发布方标识。</param>
/// <param name="CorrelationId">用于关联同一业务流程中不同消息的稳定标识。</param>
/// <param name="TraceParent">可选的发布方父追踪标识，消费入口解析后继续链路。</param>
public sealed record IntegrationEnvelope(Guid MessageId, string EventName, int Version, DateTimeOffset OccurredAt,
    JsonElement Data, long? TenantId, string Source, string CorrelationId, string? TraceParent)
{
    /// <summary>由信封内契约名称及版本组合的主题，保持版本间独立路由。</summary>
    public string Topic => $"{EventName}.v{Version}";
}

/// <summary>可靠调用在事务内只暂存，独立即时发布不受当前业务事务回滚影响。</summary>
public interface IIntegrationPublisher
{
    /// <summary>可靠发布集成事件；存在工作单元时暂存消息快照并在最终保存时同事务登记，否则独立持久登记。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="occurredAt">业务事实的原始发生时间，登记时转换为 UTC，不使用重试时间替换。</param>
    /// <param name="messageId">可选逻辑消息标识，省略时生成；同一消息重投应保持标识不变。</param>
    /// <param name="correlationId">可选业务关联标识，省略时优先使用当前追踪标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>登记消息的逻辑标识，不表示下游已经消费。</returns>
    Task<Guid> PublishAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent;
    /// <summary>显式独立发布消息，当前业务事务随后回滚也不会撤销已发出的消息。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="occurredAt">业务事实的原始发生时间，登记时转换为 UTC，不使用重试时间替换。</param>
    /// <param name="messageId">可选逻辑消息标识，省略时生成；同一消息重投应保持标识不变。</param>
    /// <param name="correlationId">可选业务关联标识，省略时优先使用当前追踪标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>登记消息的逻辑标识，不表示下游已经消费。</returns>
    Task<Guid> PublishNowAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent;
}

/// <summary>在没有业务事务时独立持久化一条消息，调度与重投由外部组件实现。</summary>
public interface IIntegrationTransport
{
    /// <summary>在独立边界持久登记完整消息信封，投递与重试由消息组件继续负责。</summary>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task PublishAsync(IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>只允许登记到当前业务事务，不能自行提交或转换成独立发送。</summary>
public interface ITransactionalOutbox
{
    /// <summary>把待发消息登记到当前业务事务，不能独立提交，也不能降级为事务外直接发送。</summary>
    /// <param name="messages">需要与当前业务变更共同提交的待发消息快照。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task RegisterAsync(IReadOnlyList<IntegrationEnvelope> messages, CancellationToken ct);
}

/// <summary>由宿主显式配置稳定的发布方标识。</summary>
/// <param name="Name">由宿主配置的稳定名称。</param>
internal sealed record MessageSource(string Name);

/// <summary>按工作单元暂存序列化快照，在最终保存时交给事务适配器并在退出时清空。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="current">当前可信身份及租户范围的只读视图。</param>
/// <param name="source">宿主配置的稳定发布方信息。</param>
internal sealed class IntegrationPublisher(IServiceProvider services, ICurrentContext current, MessageSource source)
    : IIntegrationPublisher, IFinalRegistration
{
    private readonly List<IntegrationEnvelope> _pending = [];
    private bool _registered;

    /// <summary>走可靠发布路径，优先加入当前工作单元；无工作单元时使用独立消息传输。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="occurredAt">业务事实的原始发生时间，登记时转换为 UTC，不使用重试时间替换。</param>
    /// <param name="messageId">可选逻辑消息标识，省略时生成；同一消息重投应保持标识不变。</param>
    /// <param name="correlationId">可选业务关联标识，省略时优先使用当前追踪标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>登记消息的逻辑标识，不表示下游已经消费。</returns>
    public Task<Guid> PublishAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent =>
        Publish(item, occurredAt, messageId, correlationId, false, ct);

    /// <summary>跳过当前业务工作单元，立即调用独立传输持久登记消息。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="occurredAt">业务事实的原始发生时间，登记时转换为 UTC，不使用重试时间替换。</param>
    /// <param name="messageId">可选逻辑消息标识，省略时生成；同一消息重投应保持标识不变。</param>
    /// <param name="correlationId">可选业务关联标识，省略时优先使用当前追踪标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>登记消息的逻辑标识，不表示下游已经消费。</returns>
    public Task<Guid> PublishNowAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent =>
        Publish(item, occurredAt, messageId, correlationId, true, ct);

    /// <summary>校验事件并冻结信封、时间及载荷；可靠路径按事务暂存，即时路径独立登记，失败时否决相关工作单元。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="occurredAt">业务事实的原始发生时间，登记时转换为 UTC，不使用重试时间替换。</param>
    /// <param name="messageId">可选逻辑消息标识，省略时生成；同一消息重投应保持标识不变。</param>
    /// <param name="correlationId">可选业务关联标识，省略时优先使用当前追踪标识。</param>
    /// <param name="immediate">是否明确绕过当前业务事务并独立发布。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <returns>登记消息的逻辑标识，不表示下游已经消费。</returns>
    private async Task<Guid> Publish<T>(T item, DateTimeOffset occurredAt, Guid? messageId,
        string? correlationId, bool immediate, CancellationToken ct) where T : IIntegrationEvent
    {
        using var measurement = NexDiagnostics.Begin("message.publish", ActivityKind.Producer);
        var unit = immediate ? null : services.GetService<IUnitOfWorkManager>()?.Current;
        try
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(item);
            if (messageId == Guid.Empty || occurredAt == default)
                throw new ArgumentException("必须提供有效的消息标识和发生时间。");
            var contract = EventContractAttribute.For<T>();
            var id = messageId ?? Guid.CreateVersion7();
            // 发布时固定原始时间和序列化内容，后续修改业务对象或重试投递都不能改写这份事实。
            var message = new IntegrationEnvelope(id, contract.Name, contract.Version, occurredAt.ToUniversalTime(),
                JsonSerializer.SerializeToElement(item), current.Tenant.Id, source.Name,
                correlationId ?? current.TraceId ?? id.ToString("N"), Activity.Current?.Id);
            if (unit is null)
                await services.GetRequiredService<IIntegrationTransport>().PublishAsync(message, ct);
            else
            {
                if (_registered || unit.IsRollbackOnly)
                    throw new InvalidOperationException("工作单元不能再接收待发消息。");
                if (_pending.Count == 0)
                    // 工作单元无论提交、回滚还是结果未知，都应结束本轮暂存，避免作用域内串入下一次操作。
                    unit.OnFinished(_ =>
                    {
                        _pending.Clear();
                        _registered = false;
                        return ValueTask.CompletedTask;
                    });
                _pending.Add(message);
            }
            measurement.Succeed();
            return id;
        }
        catch (Exception ex)
        {
            unit?.MarkRollbackOnly(ex);
            throw;
        }
    }

    /// <summary>将当前待发快照交给事务适配器，缺少适配器立即失败；登记后禁止追加本轮消息。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public async Task BeforeCommitAsync(CancellationToken ct)
    {
        if (_pending.Count == 0) return;
        _registered = true;
        var adapter = services.GetService<ITransactionalOutbox>() ??
            throw new InvalidOperationException("当前工作单元缺少可靠发布事务适配器。");
        await adapter.RegisterAsync(_pending.ToArray(), ct);
    }
}

/// <summary>登记可靠消息和启动核验，未声明事务支持的独立发布者仍须在运行时拒绝事务内降级。</summary>
public static class IntegrationExtensions
{
    /// <summary>登记可靠发布入口和提交参与者，配置稳定来源名称并按需要求工作单元及事务适配能力。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="source">本服务稳定且非空的发布方名称，写入每条消息信封。</param>
    /// <param name="requireTransaction">是否在启动检查中要求工作单元和事务发件箱适配，默认启用。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddIntegrationEvents(this INexDddBuilder builder, string source, bool requireTransaction = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (builder.Services.Any(d => d.ServiceType == typeof(MessageSource)))
            throw new InvalidOperationException("重复登记集成事件。");
        builder.Services.AddSingleton(new MessageSource(source));
        builder.Services.AddScoped<IntegrationPublisher>();
        builder.Services.AddScoped<IIntegrationPublisher>(sp => sp.GetRequiredService<IntegrationPublisher>());
        builder.Services.AddScoped<IUnitOfWorkParticipant>(sp => sp.GetRequiredService<IntegrationPublisher>());
        builder.RequireProvider<IIntegrationTransport>();
        if (requireTransaction)
            builder.RequireProvider<IUnitOfWorkManager>().RequireProvider<ITransactionalOutbox>();
        return builder;
    }
}
