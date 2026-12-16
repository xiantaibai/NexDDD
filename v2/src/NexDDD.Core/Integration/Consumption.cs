using System.Reflection;
using NexDDD.Diagnostics;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Integration;

/// <summary>向消息组件区分可信成功、已处理、暂时失败、永久失败和结果未知。</summary>
public enum ConsumptionResult { Success, AlreadyProcessed, RetryableFailure, PermanentFailure, UnknownOutcome }

/// <summary>将消费者身份和允许进入的范围交给入口再次校验，不能继承发送者权限。</summary>
public sealed record ConsumerIdentity(Actor Actor, TenantScope Tenant);

/// <summary>由宿主结合受信消息通道、来源、订阅和租户目录核实目标身份。</summary>
public interface IMessageAuthorizer
{
    ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>业务接收指定版本的强类型消息，原始信封用于定位及核实。</summary>
public interface IIntegrationHandler<in T> where T : IIntegrationEvent
{
    Task HandleAsync(T item, IntegrationEnvelope message, CancellationToken ct);
}

/// <summary>按订阅建立独立消费管线，行为只包围当前处理器，不替换事务边界。</summary>
public interface IConsumptionBehavior<in T> where T : IIntegrationEvent
{
    Task InvokeAsync(T item, IntegrationEnvelope message, Func<CancellationToken, Task> next, CancellationToken ct);
}

/// <summary>按消费组和版本分发已接收的消息，提供明确处理状态。</summary>
public interface IIntegrationConsumer
{
    Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct = default);
}

/// <summary>只向告警服务提供消息定位信息，不转发原始业务内容。</summary>
public sealed record DeliveryFailure(string ProviderId, string Topic, string? Group, string Direction);

/// <summary>在消息组件耗尽重试时通知运维或业务补偿流程。</summary>
public interface IDeliveryFailureSink
{
    void Notify(DeliveryFailure failure);
}

/// <summary>在明确允许业务保护的消费事务中跟踪已经持有的命令锁。</summary>
internal sealed class ConsumerExecution
{
    internal bool ProtectCommands { get; set; }
    internal HashSet<string> Locks { get; } = [];
}

/// <summary>设置单条订阅的幂等窗口。超时后只接受人工核实，不强制中止或自动接管。</summary>
public sealed class ConsumerOptions
{
    /// <summary>处理期限，默认一分钟，必须为正且不超过 3650 天。超时不代表业务已经停止。</summary>
    public TimeSpan ProcessingTimeout { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>成功标记保留时间，默认七天，必须为正且不超过 3650 天。过期后需要业务唯一键防重。</summary>
    public TimeSpan CompletedRetention { get; init; } = TimeSpan.FromDays(7);
}

/// <summary>为消费入口及授权运维提供相同的占位定位规则，分区须取自已核实的操作范围。</summary>
public static class ConsumptionKey
{
    public static string Create(string group, string partition, IntegrationEnvelope message) =>
        IdempotencyRule.Digest("consume", group, partition, message.Source, message.MessageId.ToString("N"));
}

/// <summary>向消息适配器公开不可变的订阅描述，供启动时核对组、契约及版本。</summary>
public sealed record ConsumerRoute(string Group, string Topic, Type EventType);

/// <summary>封装启动阶段确定的契约、分组、事务选择和强类型消费委托。</summary>
internal sealed record Subscription(string Group, string Topic, bool Transaction, bool Deduplicate,
    bool ProtectCommands, ConsumerOptions Options, Func<IServiceProvider, IntegrationEnvelope, Action, CancellationToken, Task> Invoke);

/// <summary>建立可信入口后再创建处理器作用域，事务完成前不向消息组件确认成功。</summary>
internal sealed class IntegrationConsumer(IServiceScopeFactory scopes, IEnumerable<Subscription> subscriptions)
    : IIntegrationConsumer
{
    private readonly Dictionary<(string, string), Subscription> _routes = subscriptions.ToDictionary(x => (x.Group, x.Topic));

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
            sp.GetRequiredService<ConsumerExecution>().ProtectCommands = route.ProtectCommands;
            await route.Invoke(sp, message, () => started = true, ct);
            ct.ThrowIfCancellationRequested();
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
    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
        => builder.AddConsumer<T, THandler>(group, new ConsumerOptions(), transactional, deduplicate, protectCommands);

    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        ConsumerOptions options, bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
    {
        ArgumentNullException.ThrowIfNull(options);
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
        services.TryAddScoped<ConsumerExecution>();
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

        static async Task Invoke(IServiceProvider sp, IntegrationEnvelope envelope, Action entering, CancellationToken ct)
        {
            var item = envelope.Data.Deserialize<T>() ?? throw new JsonException();
            foreach (var validator in sp.GetServices<IInputValidator<T>>())
            {
                var errors = await validator.ValidateAsync(item, ct);
                if (errors.Count > 0) throw new InputValidationException(errors);
            }
            Func<CancellationToken, Task> next = token => sp.GetRequiredService<THandler>().HandleAsync(item, envelope, token);
            foreach (var behavior in sp.GetServices<IConsumptionBehavior<T>>().Reverse())
            {
                var inner = next;
                next = token => behavior.InvokeAsync(item, envelope, inner, token);
            }
            ct.ThrowIfCancellationRequested();
            entering();
            await next(ct);
        }
    }

    /// <summary>与默认单服务解析顺序一致，只检查最终选中的类型，工厂和动态能力仍由消费入口核实。</summary>
    private sealed class StoreCheck(IServiceCollection services, string group, string topic, bool transaction)
        : INexDddConfigurationCheck
    {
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
