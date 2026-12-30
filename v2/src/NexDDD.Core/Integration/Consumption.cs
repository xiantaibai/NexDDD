using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Integration;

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
        var outcome = ConsumptionResult.PermanentFailure;
        try
        {
            if (message.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                message.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(message.Source) || message.OccurredAt == default ||
                !_routes.TryGetValue((group, message.Topic), out var route))
                return outcome;
            ct.ThrowIfCancellationRequested();
            await using var entry = scopes.CreateAsyncScope();
            var root = entry.ServiceProvider;
            var identity = await root.GetRequiredService<IMessageAuthorizer>().VerifyAsync(group, message, ct);
            if (identity.Actor.Kind == ActorKind.Anonymous || identity.Tenant.Id != message.TenantId)
                return outcome;
            var trace = Activity.Current?.TraceId.ToString();
            if (trace == null && ActivityContext.TryParse(parent, null, out var upstream))
                trace = upstream.TraceId.ToString();
            using var actor = root.GetRequiredService<IActorScope>().Enter(identity.Actor, trace ?? ActivityTraceId.CreateRandom().ToString());
            var tenants = root.GetService<ITenantScope>();
            if (tenants is null && identity.Tenant.Kind != TenantKind.Unresolved)
                return outcome;
            using var target = tenants?.Change(identity.Tenant);
            // 先建立可信范围，再创建业务作用域，确保依赖租户解析的服务不会捕获未验证上下文。
            await using var scope = scopes.CreateAsyncScope();
            outcome = await Execute(scope.ServiceProvider, route, message, ct);
            return outcome;
        }
        catch (Exception ex)
        {
            outcome = ex switch
            {
                CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain }
                    => ConsumptionResult.UnknownOutcome,
                UnauthorizedAccessException or InputValidationException or JsonException or
                    IdempotencyException { Status: ClaimStatus.Conflict } => ConsumptionResult.PermanentFailure,
                _ => ConsumptionResult.RetryableFailure
            };
            return outcome;
        }
        finally
        {
            // 等所有作用域释放后再记录适配器最终收到的结果，避免提前报告成功。
            if (outcome is ConsumptionResult.Success or ConsumptionResult.AlreadyProcessed) measurement.Succeed();
            else if (outcome == ConsumptionResult.UnknownOutcome) measurement.Unknown();
            NexDiagnostics.Consumed(outcome);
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
            NexDiagnostics.Claim("message.claim", state);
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
