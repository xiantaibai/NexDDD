using System.Security.Cryptography;
using System.Text.Json;

namespace NexDDD.Idempotency;

/// <summary>业务策略为同一操作提供稳定键与可选参数指纹，超时接管须显式允许。</summary>
public sealed record IdempotencyRule(string Operation, string BusinessKey, string? Fingerprint = null,
    string? Provider = null, bool AllowTakeover = false)
{
    public TimeSpan ProcessingTimeout { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan CompletedRetention { get; init; } = TimeSpan.FromDays(1);

    public static string Digest(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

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
public interface IIdempotencyPolicy<in T>
{
    IdempotencyRule Describe(T command);
}

/// <summary>在验证键及指纹后，根据可信持久化事实重建原业务回执。</summary>
public interface ICompletedResult<in T, R>
{
    Task<R> ReadAsync(T command, CancellationToken ct);
}

/// <summary>由已验证的上下文划分租户范围，未解析时应拒绝生成键。</summary>
public interface IOperationScope
{
    string Key { get; }
}

/// <summary>描述处理中的执行者、有效期与完成状态，时间点统一为 UTC。</summary>
public sealed record ExecutionRecord(string Key, string Owner, string? Fingerprint, DateTimeOffset Until, bool Completed);

/// <summary>区分本次占有、重复、参数冲突、待核实和失去所有权。</summary>
public enum ClaimStatus { Acquired, Processing, Completed, Conflict, Uncertain, LostOwnership }

/// <summary>声明实现的固定事务能力，供启动检查读取。能力随请求变化的存储应省略此特性。</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class StoreTransactionAttribute(bool transactional) : Attribute
{
    public bool Transactional { get; } = transactional;
}

/// <summary>协调独立占位、条件完成和按执行者释放，不允许旧执行者覆盖新进度。</summary>
public interface IIdempotencyStore
{
    bool Transactional { get; }
    /// <summary>每次尝试使用新所有者。处理中始终校验指纹，超时须明确授权接管。已完成到期后按新请求原子替换。</summary>
    Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct);
    Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct);
    /// <summary>仅当前处理中所有者可完成，丢失资格必须拒绝写入。事务型实现还须否决业务提交。</summary>
    Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct);
    /// <summary>仅释放仍在处理且属于该执行者的占位。调用方须先确认没有业务效果。</summary>
    Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct);
}

/// <summary>提供可区分的幂等失败类别，调用方不得据此推断资金已经回滚。</summary>
public sealed class IdempotencyException(ClaimStatus status, Exception? cause = null)
    : Exception($"幂等检查未通过，状态为 {status}。", cause)
{
    public ClaimStatus Status { get; } = status;
    public string Code => $"Idempotency.{Status}";
}
