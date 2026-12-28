using System.Reflection;
using NexDDD.Diagnostics;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Context;
using NexDDD.Dispatching;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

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

/// <summary>建立可信入口后再创建处理器作用域，事务完成前不向消息组件确认成功。</summary>
/// <param name="scopes">为每次消息执行创建独立作用域的工厂。</param>
/// <param name="subscriptions">启动阶段确定的订阅及其执行配置。</param>
internal sealed class IntegrationConsumer(IServiceScopeFactory scopes, IEnumerable<Subscription> subscriptions)
    : IIntegrationConsumer
{
    private readonly Dictionary<(string, string), Subscription> _routes = subscriptions.ToDictionary(x => (x.Group, x.Topic));

    /// <summary>验证信封和路由，建立已授权身份与租户后在新作用域执行消费，将失败分类为可重试、永久或结果未知。</summary>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>供消息适配器决定确认、重试或核实的消费结果。</returns>
    public async Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct = default)
    {
        var parent = ActivityContext.TryParse(message.TraceParent, null, out _) ? message.TraceParent : null;
        using var measurement = NexDiagnostics.Begin("message.consume", ActivityKind.Consumer, parent);
        if (message.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
            message.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(message.Source) || message.OccurredAt == default ||
            !_routes.TryGetValue((group, message.Topic), out var route))
            return ConsumptionResult.PermanentFailure;
        try
        {
            ct.ThrowIfCancellationRequested();
            await using var entry = scopes.CreateAsyncScope();
            var root = entry.ServiceProvider;
            var identity = await root.GetRequiredService<IMessageAuthorizer>().VerifyAsync(group, message, ct);
            if (identity.Actor.Kind == ActorKind.Anonymous || identity.Tenant.Id != message.TenantId)
                return ConsumptionResult.PermanentFailure;
            var trace = Activity.Current?.TraceId.ToString();
            if (trace == null && ActivityContext.TryParse(parent, null, out var upstream))
                trace = upstream.TraceId.ToString();
            using var actor = root.GetRequiredService<IActorScope>().Enter(identity.Actor, trace ?? ActivityTraceId.CreateRandom().ToString());
            var tenants = root.GetService<ITenantScope>();
            if (tenants is null && identity.Tenant.Kind != TenantKind.Unresolved)
                return ConsumptionResult.PermanentFailure;
            using var target = tenants?.Change(identity.Tenant);
            // 先建立可信范围，再创建业务作用域，确保依赖租户解析的服务不会捕获未验证上下文。
            await using var scope = scopes.CreateAsyncScope();
            var result = await Execute(scope.ServiceProvider, route, message, ct);
            measurement.Succeed();
            return result;
        }
        catch (Exception ex)
        {
            if (ex is CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain })
                measurement.Unknown();
            return ex switch
            {
                CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain }
                    => ConsumptionResult.UnknownOutcome,
                UnauthorizedAccessException or InputValidationException or JsonException or
                    IdempotencyException { Status: ClaimStatus.Conflict } => ConsumptionResult.PermanentFailure,
                _ => ConsumptionResult.RetryableFailure
            };
        }
    }

    /// <summary>按订阅配置协调占位、业务处理和工作单元；仅在尚未执行或确认回滚时释放占位，其他失败保留核实状态。</summary>
    /// <param name="sp">当前消费或处理作用域的服务容器。</param>
    /// <param name="route">与当前消费组及主题版本匹配的订阅描述。</param>
    /// <param name="message">用于定位、授权和处理的完整集成消息信封。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>供消息适配器决定确认、重试或核实的消费结果。</returns>
    private static async Task<ConsumptionResult> Execute(IServiceProvider sp, Subscription route,
        IntegrationEnvelope message, CancellationToken ct)
    {
        var clock = sp.GetRequiredService<TimeProvider>();
        var store = route.Deduplicate ? sp.GetProvider<IIdempotencyStore>() : null;
        var partition = sp.GetService<IOperationScope>()?.Key ?? "single";
        var key = ConsumptionKey.Create(route.Group, partition, message);
        var claim = new ExecutionRecord(key, Guid.NewGuid().ToString("N"),
            IdempotencyRule.Digest(message.Topic, message.Data.GetRawText()), clock.GetUtcNow() + route.Options.ProcessingTimeout, false);
        if (store != null)
        {
            if (route.Transaction != store.Transactional)
                throw new InvalidOperationException("消费事务与幂等存储能力不匹配。");
            var state = await store.ClaimAsync(claim, false, ct);
            if (state == ClaimStatus.Completed) return ConsumptionResult.AlreadyProcessed;
            if (state != ClaimStatus.Acquired) throw new IdempotencyException(state);
        }
        var started = false;
        var outcome = TransactionOutcome.Unknown;
        try
        {
            await using var unit = route.Transaction ? await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync(ct) : null;
            unit?.OnFinished(result =>
            {
                outcome = result;
                return ValueTask.CompletedTask;
            });
            if (route.ProtectCommands)
                sp.GetRequiredService<CommandExecution>().ProtectCommands = true;
            await route.Invoke(sp, message, () => started = true, ct);
            ct.ThrowIfCancellationRequested();
            // 事务型去重记录必须先加入同一事务，再由消费入口提交，组件此后才能确认成功。
            if (store != null)
                await store.CompleteAsync(claim, clock.GetUtcNow() + route.Options.CompletedRetention, ct);
            if (unit != null) await unit.CompleteAsync(ct);
            return ConsumptionResult.Success;
        }
        catch (Exception failure)
        {
            // 只有尚未进入业务管线或事务已确认回滚时，才有足够证据释放。
            if (failure is CommitOutcomeUnknownException || started && outcome != TransactionOutcome.RolledBack)
                throw new IdempotencyException(ClaimStatus.Uncertain, failure);
            if (store != null)
            {
                try { await store.ReleaseAsync(claim, CancellationToken.None); }
                catch (Exception cleanup)
                {
                    throw new IdempotencyException(ClaimStatus.Uncertain, new AggregateException(failure, cleanup));
                }
            }
            throw;
        }
    }
}

/// <summary>启动时拒绝同组同主题重复入口，允许不同版本和消费组各自独立处理。</summary>
public static class ConsumptionExtensions
{
    /// <summary>按组和事件契约登记强类型订阅，选择事务、消费去重及内层命令保护，重复路由或能力冲突立即报错。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="transactional">是否在工作单元内完成消费，默认启用。</param>
    /// <param name="deduplicate">是否使用本消费组独立的消息去重，默认关闭。</param>
    /// <param name="protectCommands">是否允许消费事务中的内部命令启用业务幂等和锁，默认关闭且要求事务模式。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <typeparam name="THandler">处理当前集成事件的具体订阅者类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
        => builder.AddConsumer<T, THandler>(group, new ConsumerOptions(), transactional, deduplicate, protectCommands);

    /// <summary>按组和事件契约登记强类型订阅，选择事务、消费去重及内层命令保护，重复路由或能力冲突立即报错。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="options">本订阅的保护开关和幂等窗口。非默认开关应集中在选项或兼容参数中的一处设置。</param>
    /// <param name="transactional">是否在工作单元内完成消费，默认启用。</param>
    /// <param name="deduplicate">是否使用本消费组独立的消息去重，默认关闭。</param>
    /// <param name="protectCommands">是否允许消费事务中的内部命令启用业务幂等和锁，默认关闭且要求事务模式。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <typeparam name="THandler">处理当前集成事件的具体订阅者类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        ConsumerOptions options, bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Transactional || options.Deduplicate || options.ProtectCommands)
        {
            if (!transactional || deduplicate || protectCommands)
                throw new ArgumentException("请在 ConsumerOptions 或兼容布尔参数中选择一处设置消费开关。", nameof(options));
            (transactional, deduplicate, protectCommands) = (options.Transactional, options.Deduplicate, options.ProtectCommands);
        }
        if (options.ProcessingTimeout <= TimeSpan.Zero || options.CompletedRetention <= TimeSpan.Zero ||
            options.ProcessingTimeout > TimeSpan.FromDays(3650) || options.CompletedRetention > TimeSpan.FromDays(3650))
            throw new ArgumentOutOfRangeException(nameof(options), "消费处理期限和完成保留期必须大于零且不超过 3650 天。");
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        var topic = EventContractAttribute.For<T>().Topic;
        var services = builder.Services;
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService || descriptor.ImplementationInstance is not ConsumerRoute route || route.Topic != topic)
                continue;
            if (route.EventType != typeof(T))
                throw new InvalidOperationException($"主题 {topic} 已绑定 {route.EventType.Name}，请为 {typeof(T).Name} 选择独立版本。");
            if (route.Group == group)
                throw new InvalidOperationException($"消费组 {group} 已绑定 {topic}，请移除重复注册。");
        }
        if (protectCommands && !transactional)
            throw new InvalidOperationException("业务命令参与消费事务需要启用工作单元。");
        services.TryAddScoped<THandler>();
        services.TryAddSingleton<IIntegrationConsumer, IntegrationConsumer>();
        services.AddSingleton(new ConsumerRoute(group, topic, typeof(T)));
        services.AddSingleton(new Subscription(group, topic, transactional, deduplicate, protectCommands, options, Invoke));
        builder.RequireProvider<IMessageAuthorizer>();
        if (transactional) builder.RequireProvider<IUnitOfWorkManager>();
        if (deduplicate)
        {
            builder.RequireProvider<IIdempotencyStore>();
            services.AddSingleton<INexDddConfigurationCheck>(new StoreCheck(services, group, topic, transactional));
        }
        return builder;

        // 反序组合消费行为后顺序进入，验证通过才标记已进入业务，以便失败时判断能否安全释放占位。
        static async Task Invoke(IServiceProvider sp, IntegrationEnvelope envelope, Action entering, CancellationToken ct)
        {
            var item = envelope.Data.Deserialize<T>() ?? throw new JsonException();
            foreach (var validator in sp.GetServices<IInputValidator<T>>())
            {
                var errors = await validator.ValidateAsync(item, ct);
                if (errors.Count > 0) throw new InputValidationException(errors);
            }
            Func<CancellationToken, Task> next = token => sp.GetRequiredService<THandler>().HandleAsync(item, envelope, token);
            // 与命令管线相同，反向构造保证消费行为按注册顺序进入。
            foreach (var behavior in sp.GetServices<IConsumptionBehavior<T>>().Reverse())
            {
                var inner = next;
                next = token => behavior.InvokeAsync(item, envelope, inner, token);
            }
            ct.ThrowIfCancellationRequested();
            // 只在验证通过且即将进入业务时标记，失败清理据此区分是否可能已经产生效果。
            entering();
            await next(ct);
        }
    }

    /// <summary>与默认单服务解析顺序一致，只检查最终选中的类型，工厂和动态能力仍由消费入口核实。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="topic">由集成事件契约名称及版本组成的主题。</param>
    /// <param name="transaction">此订阅要求的存储事务能力。</param>
    private sealed class StoreCheck(IServiceCollection services, string group, string topic, bool transaction)
        : INexDddConfigurationCheck
    {
        /// <summary>检查最终默认幂等存储声明的事务能力是否匹配订阅，动态实现仍由消费入口再次核实。</summary>
        public void Validate()
        {
            var descriptor = services.LastOrDefault(s => !s.IsKeyedService && s.ServiceType == typeof(IIdempotencyStore));
            var type = descriptor?.ImplementationType ?? descriptor?.ImplementationInstance?.GetType();
            var capability = type?.GetCustomAttribute<StoreTransactionAttribute>();
            if (capability == null || capability.Transactional == transaction) return;
            var registration = transaction ? "AddDatabaseIdempotency" : "AddRedisIdempotency";
            throw new InvalidOperationException(
                $"消费组 {group} 的主题 {topic} 需要 Transactional={transaction}，默认存储 {type!.Name} 实际 Transactional={capability.Transactional}。请用 {registration} 配置匹配的默认存储，或核对消费事务模式。");
        }
    }
}
