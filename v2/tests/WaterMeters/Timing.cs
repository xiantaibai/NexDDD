using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>只记录充值事务及回滚回调。实际重算次数由调用方独立跟踪处理器进入次数。</summary>
sealed class Timing : DbTransactionInterceptor
{
    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData data, InterceptionResult<DbTransaction> result,
        CancellationToken ct = default)
    {
        if (Client.Current.Value is { } attempt) attempt.Began = Stopwatch.GetTimestamp();
        return ValueTask.FromResult(result);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken ct = default)
    {
        if (Client.Current.Value is { } attempt && data.Context!.ChangeTracker.Entries<Posting>().Any())
        {
            attempt.Committed = Stopwatch.GetTimestamp();
            attempt.TransactionMs += Stopwatch.GetElapsedTime(attempt.Began, attempt.Committed).TotalMilliseconds;
        }
        return Task.CompletedTask;
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken ct = default)
    {
        if (Client.Current.Value is { } attempt)
        {
            attempt.Rollbacks++;
            attempt.TransactionMs += Stopwatch.GetElapsedTime(attempt.Began).TotalMilliseconds;
        }
        return Task.CompletedTask;
    }
}
