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
