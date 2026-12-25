using System.Security.Cryptography;
using System.Text.Json;

namespace NexDDD.Idempotency;

/// <summary>业务策略为同一操作提供稳定键与可选参数指纹，超时接管须显式允许。</summary>
/// <param name="Operation">稳定的业务操作名称，用于区分不同用例。</param>
/// <param name="BusinessKey">同一业务操作在重试中保持不变的标识。</param>
/// <param name="Fingerprint">可选业务参数指纹，用于拒绝同键不同参数的请求。</param>
/// <param name="Provider">可选提供程序名称，空值使用默认实现。</param>
/// <param name="AllowTakeover">是否允许超时接管，默认关闭，原执行者失权后不得提交。</param>
public sealed record IdempotencyRule(string Operation, string BusinessKey, string? Fingerprint = null,
    string? Provider = null, bool AllowTakeover = false)
{
    /// <summary>处理期限，默认一分钟，必须大于零；到期不代表原执行者已停止。</summary>
    public TimeSpan ProcessingTimeout { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>已完成操作的保留期，默认一天，必须大于零；过期后仍应依靠业务唯一约束防止重复效果。</summary>
    public TimeSpan CompletedRetention { get; init; } = TimeSpan.FromDays(1);

    /// <summary>将字段序列先序列化再计算摘要，保留字段边界以避免简单字符串拼接产生歧义。</summary>
    /// <param name="fields">参与稳定摘要的字段序列，序列化保留各字段边界及顺序。</param>
    /// <returns>字段序列对应的十六进制摘要，相同字段与顺序得到相同结果。</returns>
    public static string Digest(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

    /// <summary>校验分区、操作、业务键和正数期限，再生成用于当前操作范围的稳定幂等键。</summary>
    /// <param name="scope">已经核实的租户或操作分区键。</param>
    /// <returns>由可信分区、操作名称与业务键共同决定的幂等键。</returns>
    public string Key(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(Operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(BusinessKey);
        if (ProcessingTimeout <= TimeSpan.Zero || CompletedRetention <= TimeSpan.Zero)
            throw new InvalidOperationException("处理期限和完成保留期必须为正值。");
        return Digest(scope, Operation, BusinessKey);
    }
}

/// <summary>按命令内容决定去重依据，避免将框架状态写入命令。</summary>
/// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
public interface IIdempotencyPolicy<in T>
{
    /// <summary>从命令提取稳定业务键、可选指纹和期限，同一业务重试必须描述为同一操作。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <returns>本命令的稳定业务键、指纹、存储选择与期限配置。</returns>
    IdempotencyRule Describe(T command);
}

/// <summary>在验证键及指纹后，根据可信持久化事实重建原业务回执。</summary>
/// <typeparam name="T">需要为已完成操作重建业务回执的命令类型。</typeparam>
/// <typeparam name="R">业务处理返回的结果类型。</typeparam>
public interface ICompletedResult<in T, R>
{
    /// <summary>从可信持久化事实读取已完成操作的业务回执，调用前应已通过授权与幂等检查。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>依据已确认持久化事实重建的原业务回执。</returns>
    Task<R> ReadAsync(T command, CancellationToken ct);
}

/// <summary>由已验证的上下文划分租户范围，未解析时应拒绝生成键。</summary>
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
