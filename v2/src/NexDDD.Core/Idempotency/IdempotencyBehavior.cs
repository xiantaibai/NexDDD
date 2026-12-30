using Microsoft.Extensions.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.UnitOfWork;

namespace NexDDD.Idempotency;

/// <summary>在工作单元外申请执行资格，只在最外层命令生效。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
/// <param name="clock">提供当前 UTC 时间和时间戳的可替换时间服务。</param>
/// <param name="pending">在当前作用域关联占位完成与事务结果的状态。</param>
/// <param name="policies">当前命令的业务保护策略，实际操作应只有一个匹配策略。</param>
/// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
/// <typeparam name="R">业务处理返回的结果类型。</typeparam>
internal sealed class IdempotencyBehavior<T, R>(IServiceProvider services, TimeProvider clock, PendingClaim pending,
    IEnumerable<IIdempotencyPolicy<T>> policies) : ICommandBehavior<T, R> where T : ICommand<R>
{
    /// <summary>为外层业务取得执行资格，按存储能力协调同事务完成或提交后标记，保留无法核实的占位以阻止盲目重试。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前合法执行或已经核实完成的历史业务结果。</returns>
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var surrounding = manager?.Current;
        // 普通嵌套命令复用外层保护；仅明确启用命令保护的消费事务允许在已有事务中申请资格。
        var execution = services.GetRequiredService<CommandExecution>();
        if (execution.Nested || pending.Active ||
            surrounding != null && !execution.ProtectCommands ||
            policies.SingleOrDefault() is not { } policy)
            return await next(ct);

        var rule = policy.Describe(request);
        var scope = services.GetService<IOperationScope>()?.Key ?? "single";
        var store = services.GetProvider<IIdempotencyStore>(rule.Provider);
        if (surrounding != null && !store.Transactional)
            throw new InvalidOperationException("消费内命令去重需要同事务存储。");
        var claim = new ExecutionRecord(rule.Key(scope), Guid.NewGuid().ToString("N"), rule.Fingerprint,
            clock.GetUtcNow() + rule.ProcessingTimeout, false);
        // 在业务执行前先申请资格，重复请求不能进入处理器；读取旧回执也须先通过完整授权。
        var result = await store.ClaimAsync(claim, rule.AllowTakeover, ct);
        NexDiagnostics.Claim("command.claim", result);
        if (result == ClaimStatus.Completed && services.GetService<ICompletedResult<T, R>>() is { } replay)
            return await replay.ReadAsync(request, ct);
        if (result != ClaimStatus.Acquired)
            throw new IdempotencyException(result);

        if (surrounding != null)
        {
            surrounding.OnFinished(async outcome =>
            {
                if (outcome == TransactionOutcome.RolledBack)
                    await store.ReleaseAsync(claim, CancellationToken.None);
            });
            var response = await next(ct);
            await store.CompleteAsync(claim, clock.GetUtcNow() + rule.CompletedRetention, ct);
            return response;
        }

        pending.Active = true;
        // 事务型存储在最终提交前条件完成，独立存储只能在业务确认返回后另行标记。
        pending.Finish = store.Transactional
            ? token => store.CompleteAsync(claim, clock.GetUtcNow() + rule.CompletedRetention, token)
            : null;
        try
        {
            R value;
            try
            {
                value = await next(ct);
            }
            catch (CommitOutcomeUnknownException ex)
            {
                // 不释放未决占位。仅在同事务完成记录可核实且存在回执读取器时返回历史结果。
                if (store.Transactional)
                {
                    try
                    {
                        await using var verificationScope = services.CreateAsyncScope();
                        // 新作用域重新读取持久化事实，不能用原事务的跟踪状态证明提交已经成功。
                        var fresh = verificationScope.ServiceProvider;
                        var state = await fresh.GetProvider<IIdempotencyStore>(rule.Provider)
                            .InspectAsync(claim.Key, CancellationToken.None);
                        if (state is { Completed: true } && state.Owner == claim.Owner &&
                            fresh.GetService<ICompletedResult<T, R>>() is { } reader)
                            return await reader.ReadAsync(request, CancellationToken.None);
                    }
                    catch (Exception verification)
                    {
                        throw new IdempotencyException(ClaimStatus.Uncertain, new AggregateException(ex, verification));
                    }
                }
                throw;
            }
            catch (Exception failure)
            {
                // 提交后外层行为抛错、回滚未确认以及无事务执行失败都不能证明业务无效果。
                if (manager is null || pending.Outcome is TransactionOutcome.Committed or TransactionOutcome.Unknown)
                    throw new IdempotencyException(ClaimStatus.Uncertain, failure);
                try { await store.ReleaseAsync(claim, CancellationToken.None); }
                catch (Exception cleanup)
                {
                    throw new IdempotencyException(ClaimStatus.Uncertain, new AggregateException(failure, cleanup));
                }
                throw;
            }

            if (store.Transactional && !pending.Registered)
                throw new IdempotencyException(ClaimStatus.Uncertain);
            if (!store.Transactional)
            {
                // 此时业务可能已经提交，独立标记失败只能报告未决，不能释放占位后重新执行业务。
                try
                {
                    await store.CompleteAsync(claim, clock.GetUtcNow() + rule.CompletedRetention, CancellationToken.None);
                }
                catch (Exception failure)
                {
                    throw new IdempotencyException(ClaimStatus.Uncertain, failure);
                }
            }
            return value;
        }
        finally
        {
            pending.Active = false;
            pending.Outcome = null;
            pending.Registered = false;
            pending.Finish = null;
        }
    }
}

/// <summary>将当前占位的条件更新加入最终提交，提前保存时不触发。</summary>
internal sealed class PendingClaim : IUnitOfWorkParticipant
{
    /// <summary>当前外层操作是否持有占位，供嵌套命令复用保护范围。</summary>
    internal bool Active { get; set; }
    /// <summary>占位完成是否已加入最终事务，成功返回前据此核对事务保护确实生效。</summary>
    internal bool Registered { get; set; }
    /// <summary>工作单元确认的最终结果，空值表示尚未获得事务结果。</summary>
    internal TransactionOutcome? Outcome { get; set; }
    /// <summary>待最终提交前执行的条件完成委托，独立存储不使用此同事务入口。</summary>
    internal Func<CancellationToken, Task>? Finish { get; set; }

    /// <summary>仅为活动占位跟踪事务结果。在收到回滚确认前始终保守地视为结果未知。</summary>
    /// <param name="context">当前命令的新事务，只登记完成回调，不参与事务所有权管理。</param>
    internal void Observe(IUnitOfWorkContext context)
    {
        if (!Active) return;
        Outcome = TransactionOutcome.Unknown;
        context.OnFinished(outcome =>
        {
            Outcome = outcome;
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>在最终提交前执行本次占位的条件完成，并记录已登记状态；提前保存不会调用此参与者。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public async Task BeforeCommitAsync(CancellationToken ct)
    {
        if (Finish is null)
            return;
        await Finish(ct);
        Registered = true;
    }
}

/// <summary>注册幂等能力，迟于工作单元配置时仍在事务外获取占位。</summary>
public static class IdempotencyExtensions
{
    /// <summary>按作用域登记一次待完成占位及提交参与者，并把幂等保护安排在锁和工作单元之前。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddIdempotency(this INexDddBuilder builder)
    {
        var services = builder.Services;
        if (services.Any(s => s.ServiceType == typeof(PendingClaim)))
            return builder;
        services.AddScoped<PendingClaim>();
        services.AddScoped<UnitOfWorkStarted>(sp => sp.GetRequiredService<PendingClaim>().Observe);
        services.AddScoped<IUnitOfWorkParticipant>(sp => sp.GetRequiredService<PendingClaim>());
        return builder.AddCommandBehavior(typeof(IdempotencyBehavior<,>));
    }

    /// <summary>启用幂等管线并为指定命令登记业务策略，要求至少配置一个可选的幂等存储。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
    /// <typeparam name="TPolicy">当前命令对应的业务保护策略类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddIdempotencyPolicy<T, TPolicy>(this INexDddBuilder builder)
        where TPolicy : class, IIdempotencyPolicy<T>
    {
        builder.AddIdempotency().RequireAnyProvider<IIdempotencyStore>("AddDatabaseIdempotency 或 AddRedisIdempotency");
        return builder.AddProvider<IIdempotencyPolicy<T>, TPolicy>();
    }
}
