using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Idempotency;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>由宿主在已授权的数据源范围内按需调度，永远保留处理中和未过期的记录。</summary>
public interface IDatabaseIdempotencyCleanup
{
    /// <summary>每次最多处理 1 至 1000 条，返回实际删除数。并发回收可能导致实际数量较小。</summary>
    Task<int> DeleteExpiredAsync(int batchSize = 200, CancellationToken ct = default);
}

/// <summary>在独立上下文选取有限数量的过期键，删除时再次核对完成状态和截止时间。</summary>
internal sealed class DatabaseIdempotencyCleanup(IServiceScopeFactory scopes, TimeProvider clock) : IDatabaseIdempotencyCleanup
{
    public async Task<int> DeleteExpiredAsync(int batchSize, CancellationToken ct)
    {
        if (batchSize is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(batchSize), "每批应为 1 至 1000 条。");
        ct.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var records = scope.ServiceProvider.GetRequiredService<EfSession>().Context.Set<ExecutionRecord>();
        var now = clock.GetUtcNow();
        var expired = records.Where(x => x.Completed && x.Until <= now);
        var keys = await expired.OrderBy(x => x.Until).ThenBy(x => x.Key)
            .Select(x => x.Key).Take(batchSize).ToArrayAsync(ct);
        return keys.Length == 0 ? 0 : await expired.Where(x => keys.Contains(x.Key)).ExecuteDeleteAsync(ct);
    }
}
