namespace NexDDD.Idempotency;

/// <summary>表示运维已停止原执行者并通过持久化业务凭证确认的最终事实。</summary>
public enum VerifiedOutcome
{
    /// <summary>运维已确认原执行没有产生业务效果，可以按快照释放占位。</summary>
    NoEffect = 1,
    /// <summary>运维已确认业务生效，应重新保留完成标记。</summary>
    Applied = 2
}

/// <summary>可选的人工恢复能力。只允许处理仍与检查快照一致且已经超时的处理中记录。</summary>
public interface IIdempotencyRecovery
{
    /// <summary>依据人工核实事实处理与观察快照一致的超时占位；无效果则释放，已生效则重新保留，返回假时重新核对。</summary>
    /// <param name="observed">人工核实前读取的执行记录快照，恢复时须保持一致。</param>
    /// <param name="outcome">已经确认的事务结果或人工核实事实。</param>
    /// <param name="retention">确认业务已生效后继续保留完成标记的时长。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>观察快照仍匹配且恢复成功时为真，否则须重新读取核实。</returns>
    Task<bool> ResolveAsync(ExecutionRecord observed, VerifiedOutcome outcome, TimeSpan retention, CancellationToken ct = default);
}
