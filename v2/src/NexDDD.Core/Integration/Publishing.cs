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
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class EventContractAttribute(string name, int version) : Attribute
{
    public string Name { get; } = !string.IsNullOrWhiteSpace(name) && name.All(c =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? name : throw new ArgumentException("事件名称无效。");
    public int Version { get; } = version > 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
    public string Topic => $"{Name}.v{Version}";

    public static EventContractAttribute For<T>() where T : IIntegrationEvent =>
        Contract<T>.Value ?? throw new InvalidOperationException("集成事件需要声明名称和版本。");

    /// <summary>为每个不可变事件契约保留一次特性查找结果，不持有服务或租户状态。</summary>
    private static class Contract<T> where T : IIntegrationEvent
    {
        internal static readonly EventContractAttribute? Value = typeof(T).GetCustomAttribute<EventContractAttribute>();
    }
}

/// <summary>冻结消息标识、原始时间、契约和业务快照，区分公共信封和组件内部投递编号。</summary>
public sealed record IntegrationEnvelope(Guid MessageId, string EventName, int Version, DateTimeOffset OccurredAt,
    JsonElement Data, long? TenantId, string Source, string CorrelationId, string? TraceParent)
{
    public string Topic => $"{EventName}.v{Version}";
}

/// <summary>可靠调用在事务内只暂存，独立即时发布不受当前业务事务回滚影响。</summary>
public interface IIntegrationPublisher
{
    Task<Guid> PublishAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent;
    Task<Guid> PublishNowAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent;
}

/// <summary>在没有业务事务时独立持久化一条消息，调度与重投由外部组件实现。</summary>
public interface IIntegrationTransport
{
    Task PublishAsync(IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>只允许登记到当前业务事务，不能自行提交或转换成独立发送。</summary>
public interface ITransactionalOutbox
{
    Task RegisterAsync(IReadOnlyList<IntegrationEnvelope> messages, CancellationToken ct);
}

/// <summary>由宿主显式配置稳定的发布方标识。</summary>
internal sealed record MessageSource(string Name);

/// <summary>按工作单元暂存序列化快照，在最终保存时交给事务适配器并在退出时清空。</summary>
internal sealed class IntegrationPublisher(IServiceProvider services, ICurrentContext current, MessageSource source)
    : IIntegrationPublisher, IFinalRegistration
{
    private readonly List<IntegrationEnvelope> _pending = [];
    private bool _registered;

    public Task<Guid> PublishAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent =>
        Publish(item, occurredAt, messageId, correlationId, false, ct);

    public Task<Guid> PublishNowAsync<T>(T item, DateTimeOffset occurredAt, Guid? messageId = null,
        string? correlationId = null, CancellationToken ct = default) where T : IIntegrationEvent =>
        Publish(item, occurredAt, messageId, correlationId, true, ct);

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
