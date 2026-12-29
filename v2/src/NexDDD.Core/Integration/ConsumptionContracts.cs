using NexDDD.Context;
using NexDDD.Idempotency;

namespace NexDDD.Integration;

/// <summary>向消息组件区分可信成功、已处理、暂时失败、永久失败和结果未知。</summary>
public enum ConsumptionResult
{
    /// <summary>业务处理已成功完成所选消费边界。</summary>
    Success,
    /// <summary>本消费组已经完成该消息，跳过重复业务处理。</summary>
    AlreadyProcessed,
    /// <summary>暂时失败，消息组件可按重试策略再次投递。</summary>
    RetryableFailure,
    /// <summary>信封、授权或输入等永久错误，应停止常规重试。</summary>
    PermanentFailure,
    /// <summary>本次业务结果待核实，不能直接确认为成功或盲目重执行业务。</summary>
    UnknownOutcome
}

/// <summary>将消费者身份和允许进入的范围交给入口再次校验，不能继承发送者权限。</summary>
/// <param name="Actor">经可信入口确认的操作主体。</param>
/// <param name="Tenant">本次操作已经授权的租户或平台范围。</param>
public sealed record ConsumerIdentity(Actor Actor, TenantScope Tenant);

/// <summary>由宿主结合受信消息通道、来源、订阅和租户目录核实目标身份。</summary>
public interface IMessageAuthorizer
{
    /// <summary>结合受信通道、消息来源和订阅核实消费身份及租户，不能继承发布者权限。</summary>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>可用于建立消费入口的主体及已核实目标租户。</returns>
    ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>业务接收指定版本的强类型消息，原始信封用于定位及核实。</summary>
/// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
public interface IIntegrationHandler<in T> where T : IIntegrationEvent
{
    /// <summary>处理指定版本的集成事件，使用原始信封定位消息，事务成功前不能向组件报告消费成功。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task HandleAsync(T item, IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>按订阅建立独立消费管线，行为只包围当前处理器，不替换事务边界。</summary>
/// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
public interface IConsumptionBehavior<in T> where T : IIntegrationEvent
{
    /// <summary>包裹当前订阅的业务处理器，向下传递消息和取消信号，事务范围由外层消费入口维护。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task InvokeAsync(T item, IntegrationEnvelope message, Func<CancellationToken, Task> next, CancellationToken ct);
}

/// <summary>按消费组和版本分发已接收的消息，提供明确处理状态。</summary>
public interface IIntegrationConsumer
{
    /// <summary>按消费组及主题版本分发消息，返回明确消费状态供消息组件决定确认、重试或人工核实。</summary>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>供消息适配器决定确认、重试或核实的消费结果。</returns>
    Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct = default);
}

/// <summary>只向告警服务提供消息定位信息，不转发原始业务内容。</summary>
/// <param name="ProviderId">消息组件内部的定位标识，不替代公共消息标识。</param>
/// <param name="Topic">由稳定事件名称及版本组合的主题。</param>
/// <param name="Group">独立完成消息处理的消费组名称。</param>
/// <param name="Direction">失败消息的投递方向，供告警定位。</param>
public sealed record DeliveryFailure(string ProviderId, string Topic, string? Group, string Direction);

/// <summary>在消息组件耗尽重试时通知运维或业务补偿流程。</summary>
public interface IDeliveryFailureSink
{
    /// <summary>接收消息组件重试耗尽的定位信息，供宿主触发告警或补偿，不携带原始业务载荷。</summary>
    /// <param name="failure">待分类或通知的失败信息。</param>
    void Notify(DeliveryFailure failure);
}

/// <summary>集中配置单条订阅的事务、保护和幂等窗口。超时后只接受人工核实，不强制中止或自动接管。</summary>
public sealed class ConsumerOptions
{
    /// <summary>是否由消费入口管理本地工作单元，默认启用。关闭后业务副作用无法随消费失败回滚。</summary>
    public bool Transactional { get; init; } = true;
    /// <summary>是否按组去重消息，默认关闭。开启后需要与事务模式匹配的默认幂等存储。</summary>
    public bool Deduplicate { get; init; }
    /// <summary>消费事务内是否允许命令应用业务锁和幂等，默认关闭。开启时必须使用事务。</summary>
    public bool ProtectCommands { get; init; }
    /// <summary>处理期限，默认一分钟，必须为正且不超过 3650 天。超时不代表业务已经停止。</summary>
    public TimeSpan ProcessingTimeout { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>成功标记保留时间，默认七天，必须为正且不超过 3650 天。过期后需要业务唯一键防重。</summary>
    public TimeSpan CompletedRetention { get; init; } = TimeSpan.FromDays(7);
}

/// <summary>为消费入口及授权运维提供相同的占位定位规则，分区须取自已核实的操作范围。</summary>
public static class ConsumptionKey
{
    /// <summary>组合消费组、可信分区、发布来源和消息标识生成稳定键，使不同组分别去重。</summary>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="partition">从可信操作上下文取得的消费分区。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <returns>当前消费组、可信分区、来源和消息标识共同决定的去重键。</returns>
    public static string Create(string group, string partition, IntegrationEnvelope message) =>
        IdempotencyRule.Digest("consume", group, partition, message.Source, message.MessageId.ToString("N"));
}

/// <summary>向消息适配器公开不可变的订阅描述，供启动时核对组、契约及版本。</summary>
/// <param name="Group">独立完成消息处理的消费组名称。</param>
/// <param name="Topic">由稳定事件名称及版本组合的主题。</param>
/// <param name="EventType">订阅所绑定的强类型事件类型。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public sealed record ConsumerRoute(string Group, string Topic, Type EventType);

/// <summary>封装启动阶段确定的契约、分组、事务选择和强类型消费委托。</summary>
/// <param name="Group">独立完成消息处理的消费组名称。</param>
/// <param name="Topic">由稳定事件名称及版本组合的主题。</param>
/// <param name="Transaction">是否由消费入口管理本地事务。</param>
/// <param name="Deduplicate">是否在当前消费组内启用消息去重。</param>
/// <param name="ProtectCommands">是否在消费事务内启用业务命令的幂等和资源锁。</param>
/// <param name="Options">当前订阅的处理期限和完成标记保留配置。</param>
/// <param name="Invoke">绑定当前订阅类型的业务执行委托。</param>
internal sealed record Subscription(string Group, string Topic, bool Transaction, bool Deduplicate,
    bool ProtectCommands, ConsumerOptions Options, Func<IServiceProvider, IntegrationEnvelope, Action, CancellationToken, Task> Invoke);
