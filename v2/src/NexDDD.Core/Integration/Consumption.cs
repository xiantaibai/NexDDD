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

/// <summary>封装启动阶段确定的契约、分组、事务选择和强类型消费委托。</summary>
internal sealed record Subscription(string Group, string Topic, bool Transaction, bool Deduplicate,
    bool ProtectCommands, Func<IServiceProvider, IntegrationEnvelope, CancellationToken, Task> Invoke);

/// <summary>建立可信入口后再创建处理器作用域，事务完成前不向消息组件确认成功。</summary>
internal sealed class IntegrationConsumer(IServiceScopeFactory scopes, IEnumerable<Subscription> subscriptions)
    : IIntegrationConsumer
{
    private readonly Dictionary<(string, string), Subscription> _routes = subscriptions.ToDictionary(x => (x.Group, x.Topic));

    public async Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct = default)
    {
        var parent = ActivityContext.TryParse(message.TraceParent, null, out _) ? message.TraceParent : null;
        using var measurement = NexDiagnostics.Begin("message.consume", ActivityKind.Consumer, parent);
        if (message.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(message.Source) || message.OccurredAt == default ||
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
        var key = IdempotencyRule.Digest("consume", route.Group, partition, message.Source, message.MessageId.ToString("N"));
        var claim = new ExecutionRecord(key, Guid.NewGuid().ToString("N"),
            IdempotencyRule.Digest(message.Topic, message.Data.GetRawText()), clock.GetUtcNow().AddMinutes(1), false);
        if (store != null)
        {
            if (route.Transaction != store.Transactional)
                throw new InvalidOperationException("消费事务与幂等存储能力不匹配。");
            var state = await store.ClaimAsync(claim, false, ct);
            if (state == ClaimStatus.Completed) return ConsumptionResult.AlreadyProcessed;
            if (state != ClaimStatus.Acquired) throw new IdempotencyException(state);
        }
        var confirmedRollback = false;
        try
        {
            await using var unit = route.Transaction ? await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync(ct) : null;
            unit?.OnFinished(outcome =>
            {
                confirmedRollback = outcome == TransactionOutcome.RolledBack;
                return ValueTask.CompletedTask;
            });
            sp.GetRequiredService<ConsumerExecution>().ProtectCommands = route.ProtectCommands;
            await route.Invoke(sp, message, ct);
            ct.ThrowIfCancellationRequested();
            if (store != null)
                await store.CompleteAsync(claim, clock.GetUtcNow().AddDays(7), ct);
            if (unit != null) await unit.CompleteAsync(ct);
            return ConsumptionResult.Success;
        }
        catch
        {
            if (store != null && confirmedRollback)
                await store.ReleaseAsync(claim, CancellationToken.None);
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
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        var topic = EventContractAttribute.For<T>().Topic;
        var services = builder.Services;
        if (services.Any(d => !d.IsKeyedService && d.ImplementationInstance is Subscription s && s.Group == group && s.Topic == topic))
            throw new InvalidOperationException("消费组和消息契约已经绑定。");
        if (protectCommands && !transactional)
            throw new InvalidOperationException("业务命令参与消费事务需要启用工作单元。");
        services.TryAddScoped<ConsumerExecution>();
        services.TryAddScoped<THandler>();
        services.TryAddSingleton<IIntegrationConsumer, IntegrationConsumer>();
        services.AddSingleton(new Subscription(group, topic, transactional, deduplicate, protectCommands, Invoke));
        builder.RequireProvider<IMessageAuthorizer>();
        if (transactional) builder.RequireProvider<IUnitOfWorkManager>();
        if (deduplicate) builder.RequireProvider<IIdempotencyStore>();
        return builder;

        static async Task Invoke(IServiceProvider sp, IntegrationEnvelope envelope, CancellationToken ct)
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
            await next(ct);
        }
    }
}
