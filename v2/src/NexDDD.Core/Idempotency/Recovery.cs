namespace NexDDD.Idempotency;

/// <summary>表示运维已停止原执行者并通过持久化业务凭证确认的最终事实。</summary>
public enum VerifiedOutcome { NoEffect = 1, Applied = 2 }

/// <summary>可选的人工恢复能力。只允许处理仍与检查快照一致且已经超时的处理中记录。</summary>
public interface IIdempotencyRecovery
{
    /// <summary>核实无效果后按快照释放，已有业务效果则从核实时间重新保留。返回假时须重新核对。</summary>
    Task<bool> ResolveAsync(ExecutionRecord observed, VerifiedOutcome outcome, TimeSpan retention, CancellationToken ct = default);
}
