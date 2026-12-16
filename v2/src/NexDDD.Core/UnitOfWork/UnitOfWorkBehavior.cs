using Microsoft.Extensions.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;

namespace NexDDD.UnitOfWork;

/// <summary>由最外层命令拥有工作单元，内层异常使整个工作单元只能回滚。</summary>
public sealed class UnitOfWorkBehavior<T, R>(IUnitOfWorkManager manager) : ICommandBehavior<T, R>
    where T : ICommand<R>
{
    private readonly IServiceProvider? _services;

    /// <summary>由宿主将外层命令的占位与实际事务结果关联，保留直接构造入口。</summary>
    public UnitOfWorkBehavior(IUnitOfWorkManager manager, IServiceProvider services) : this(manager) =>
        _services = services;

    public async Task<R> InvokeAsync(T command, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        if (manager.Current is { } current)
        {
            try
            {
                return await next(ct);
            }
            catch (Exception ex)
            {
                current.MarkRollbackOnly(ex);
                throw;
            }
        }
        await using var unit = await manager.BeginAsync(ct);
        if (_services?.GetService<PendingClaim>() is { Active: true } pending)
        {
            pending.Outcome = TransactionOutcome.Unknown;
            unit.OnFinished(outcome =>
            {
                pending.Outcome = outcome;
                return ValueTask.CompletedTask;
            });
        }
        try
        {
            var result = await next(ct);
            await unit.CompleteAsync(ct);
            return result;
        }
        catch (ConcurrencyConflictException conflict)
        {
            unit.OnFinished(outcome =>
            {
                conflict.RolledBackBy = outcome == TransactionOutcome.RolledBack ? new(manager) : null;
                return ValueTask.CompletedTask;
            });
            throw;
        }
    }
}
