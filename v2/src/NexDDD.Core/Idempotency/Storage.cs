namespace NexDDD.Idempotency;

/// <summary>由已验证的上下文划分租户范围，未解析时应拒绝生成键。</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface IOperationScope
{
    /// <summary>由可信上下文提供的操作分区，同租户的同一业务重试应保持一致。</summary>
    string Key { get; }
}

/// <summary>描述处理中的执行者、有效期与完成状态，时间点统一为 UTC。</summary>
/// <param name="Key">在可信操作范围内定位同一笔业务的稳定键。</param>
/// <param name="Owner">本次执行者的唯一标识，每次尝试重新生成。</param>
/// <param name="Fingerprint">可选业务参数指纹，用于拒绝同键不同参数的请求。</param>
/// <param name="Until">处理期限或完成保留截止的 UTC 时间点，取决于记录状态。</param>
/// <param name="Completed">是否已完成，完成状态须有相应持久化证据。</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public sealed record ExecutionRecord(string Key, string Owner, string? Fingerprint, DateTimeOffset Until, bool Completed);

/// <summary>区分本次占有、重复、参数冲突、待核实和失去所有权。</summary>
public enum ClaimStatus
{
    /// <summary>当前尝试已取得执行资格。</summary>
    Acquired,
    /// <summary>相同操作仍由其他执行者处理。</summary>
    Processing,
    /// <summary>相同操作已完成且完成记录仍在保留期。</summary>
    Completed,
    /// <summary>相同业务键对应的参数指纹不一致。</summary>
    Conflict,
    /// <summary>缺少业务生效或回滚证据，需要核实后再决定后续动作。</summary>
    Uncertain,
    /// <summary>原执行者已失去资格，不得继续完成当前操作。</summary>
    LostOwnership
}

/// <summary>声明实现的固定事务能力，供启动检查读取。能力随请求变化的存储应省略此特性。</summary>
/// <param name="transactional">该存储是否固定支持与业务变更同事务完成，必须显式声明。</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class StoreTransactionAttribute(bool transactional) : Attribute
{
    /// <summary>实现是否固定支持同业务事务完成，用于启动阶段能力核对。</summary>
    public bool Transactional { get; } = transactional;
}

/// <summary>协调独立占位、条件完成和按执行者释放，不允许旧执行者覆盖新进度。</summary>
public interface IIdempotencyStore
{
    /// <summary>完成记录是否与业务变更共同提交；独立缓存不能声明具有此事务保证。</summary>
    bool Transactional { get; }
    /// <summary>原子申请执行资格，每次使用新所有者；处理中校验指纹，超时接管必须显式授权，完成记录到期后可原子替换。</summary>
    /// <param name="claim">携带稳定键、执行者和期限的本次占位记录。</param>
    /// <param name="allowTakeover">是否明确允许接管超时执行，超时本身不能证明原执行者已停止。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>本次申请的占位状态，只有取得资格后才可执行业务。</returns>
    Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct);
    /// <summary>读取指定幂等键的持久化快照，供提交结果核实或授权恢复使用，不据此自动取得执行权。</summary>
    /// <param name="key">需要检查的稳定幂等键。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前执行记录快照，不存在时为空。</returns>
    Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct);
    /// <summary>仅允许当前处理中所有者完成占位；失权必须失败，事务型实现还须否决业务提交。</summary>
    /// <param name="claim">携带稳定键、执行者和期限的本次占位记录。</param>
    /// <param name="until">本次完成标记保留到的 UTC 时间点。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct);
    /// <summary>只释放仍属于该执行者的处理中占位；调用方须先确认业务没有生效，不能释放未决提交。</summary>
    /// <param name="claim">携带稳定键、执行者和期限的本次占位记录。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct);
}

/// <summary>提供可区分的幂等失败类别，调用方不得据此推断资金已经回滚。</summary>
/// <param name="status">可区分的幂等处理状态。</param>
/// <param name="cause">用于追踪失败来源的可选内部异常。</param>
public sealed class IdempotencyException(ClaimStatus status, Exception? cause = null)
    : Exception($"幂等检查未通过，状态为 {status}。", cause)
{
    /// <summary>本次幂等检查失败的可区分类别，不直接证明业务已回滚。</summary>
    public ClaimStatus Status { get; } = status;
    /// <summary>由失败类别生成的稳定公开错误码，供入口映射响应。</summary>
    public string Code => $"Idempotency.{Status}";
}
