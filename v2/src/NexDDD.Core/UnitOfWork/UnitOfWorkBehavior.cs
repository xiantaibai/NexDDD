using NexDDD.Dispatching;

namespace NexDDD.UnitOfWork;

/// <summary>由最外层命令拥有工作单元，内层异常使整个工作单元只能回滚。</summary>
public sealed class UnitOfWorkBehavior<T, R>(IUnitOfWorkManager manager) : ICommandBehavior<T, R>
    where T : ICommand<R>
{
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
