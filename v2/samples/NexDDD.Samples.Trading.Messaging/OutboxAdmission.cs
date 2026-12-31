using Npgsql;

namespace NexDDD.Samples.Trading.Messaging;

/// <summary>为单个 PostgreSQL 交易发布进程控制待发积压。全进程复用一个实例，所有写入批次均通过同一个入口。</summary>
public sealed class OutboxAdmission
{
    private readonly int _limit;
    private int _active;

    /// <summary>设置未确认消息的总上限，仅在选择此入口时增加每批一次的数据库查询。</summary>
    /// <param name="limit">可容纳的待发消息条数，必须为正整数。多个进程需在上游另行协调配额。</param>
    public OutboxAdmission(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
    }

    /// <summary>在申请幂等键之前检查本批是否能全部准入。只对新批次限流，不干预已登记消息的恢复。</summary>
    /// <param name="messages">本批最多可能登记的消息数，必须为正整数。交易示例每笔最多一条。</param>
    /// <param name="submit">负责等待整批提交的操作。各笔独立入账，失败时按原付款号逐笔核实。</param>
    /// <param name="ct">控制查询和业务操作的取消信号。取消或故障向上抛出，不自动重试。</param>
    /// <returns>执行完毕返回真。已有批次执行或余量不足时返回假，此时没有调用业务操作。</returns>
    public async Task<bool> TrySubmitAsync(int messages, Func<CancellationToken, Task> submit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(messages);
        ArgumentNullException.ThrowIfNull(submit);
        ct.ThrowIfCancellationRequested();
        if (messages > _limit || Interlocked.CompareExchange(ref _active, 1, 0) != 0) return false;
        try
        {
            // 只需要知道剩余容量能否容纳整批。读取完即归还连接，避免业务事务再占用一个连接名额。
            await using (var db = new NpgsqlConnection(MessagingHost.Connection))
            {
                await db.OpenAsync(ct);
                await using var check = new NpgsqlCommand("""
                    SELECT EXISTS (
                        SELECT 1 FROM cap.published WHERE "StatusName" IS DISTINCT FROM 'Succeeded'
                        OFFSET @remaining LIMIT 1
                    )
                    """, db);
                check.Parameters.AddWithValue("remaining", _limit - messages);
                if (await check.ExecuteScalarAsync(ct) is true) return false;
            }
            ct.ThrowIfCancellationRequested();
            await submit(ct);
            return true;
        }
        finally { Volatile.Write(ref _active, 0); }
    }
}
