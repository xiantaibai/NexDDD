using NexDDD.Integration;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.UnitOfWork;

namespace NexDDD.Idempotency;

/// <summary>在工作单元外申请执行资格，只在最外层命令生效。</summary>
internal sealed class IdempotencyBehavior<T, R>(IServiceProvider services, TimeProvider clock, PendingClaim pending,
    IEnumerable<IIdempotencyPolicy<T>> policies) : ICommandBehavior<T, R> where T : ICommand<R>
{
    public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        var manager = services.GetService<IUnitOfWorkManager>();
        var surrounding = manager?.Current;
        if (services.GetService<IDispatcher>() is Dispatcher { Nested: true } || pending.Active ||
            surrounding != null && services.GetService<ConsumerExecution>()?.ProtectCommands != true ||
            policies.SingleOrDefault() is not { } policy)
            return await next(ct);

        var rule = policy.Describe(request);
        var scope = services.GetService<IOperationScope>()?.Key ?? "single";
        var store = services.GetProvider<IIdempotencyStore>(rule.Provider);
        if (surrounding != null && !store.Transactional)
            throw new InvalidOperationException("消费内命令去重需要同事务存储。");
        var claim = new ExecutionRecord(rule.Key(scope), Guid.NewGuid().ToString("N"), rule.Fingerprint,
            clock.GetUtcNow() + rule.ProcessingTimeout, false);
        var result = await store.ClaimAsync(claim, rule.AllowTakeover, ct);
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
    internal bool Active { get; set; }
    internal bool Registered { get; set; }
    internal TransactionOutcome? Outcome { get; set; }
    internal Func<CancellationToken, Task>? Finish { get; set; }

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
    public static INexDddBuilder AddIdempotency(this INexDddBuilder builder)
    {
        var services = builder.Services;
        if (services.Any(s => s.ServiceType == typeof(PendingClaim)))
            return builder;
        services.AddScoped<PendingClaim>();
        services.AddScoped<IUnitOfWorkParticipant>(sp => sp.GetRequiredService<PendingClaim>());
        return builder.AddProtection(typeof(IdempotencyBehavior<,>), beforeLock: true);
    }

    public static INexDddBuilder AddIdempotencyPolicy<T, TPolicy>(this INexDddBuilder builder)
        where TPolicy : class, IIdempotencyPolicy<T>
    {
        builder.AddIdempotency().RequireAnyProvider<IIdempotencyStore>("AddDatabaseIdempotency 或 AddRedisIdempotency");
        return builder.AddProvider<IIdempotencyPolicy<T>, TPolicy>();
    }
}
