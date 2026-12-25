namespace NexDDD.Domain;

/// <summary>声明由持久化适配维护的乐观并发版本。</summary>
public interface IHasVersion
{
    /// <summary>由持久化适配维护的并发版本，条件写入据此识别过期状态。</summary>
    long Version { get; }
}

/// <summary>声明数据所属租户，空值表示尚未分配。</summary>
public interface IHasTenant
{
    /// <summary>记录所属租户的标识，空值表示尚未分配，不能作为授权依据。</summary>
    long? TenantId { get; }
}

/// <summary>声明逻辑删除状态，供查询过滤器识别。</summary>
public interface ISoftDelete
{
    /// <summary>逻辑删除标记，常规查询应过滤已删除记录。</summary>
    bool IsDeleted { get; }
}

/// <summary>公开创建时的 UTC 时间点与操作主体标识。</summary>
public interface ICreationAudited
{
    /// <summary>记录创建时的 UTC 时间点。</summary>
    DateTimeOffset CreatedAt { get; }
    /// <summary>创建记录的操作主体标识，无可用主体时可为空。</summary>
    string? CreatedBy { get; }
}

/// <summary>公开最后修改的 UTC 时间点与操作主体，尚未修改时为空。</summary>
public interface IModificationAudited
{
    /// <summary>最近一次修改的 UTC 时间点，尚未修改时为空。</summary>
    DateTimeOffset? ModifiedAt { get; }
    /// <summary>最近一次修改的主体标识，尚未修改或无主体时为空。</summary>
    string? ModifiedBy { get; }
}

/// <summary>为需要创建和修改审计的聚合预留持久化字段，不强制启用租户或软删除。</summary>
/// <param name="id">调用方显式传入的稳定标识。</param>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public abstract class AuditedAggregateRoot<TId>(TId id) : AggregateRoot<TId>(id),
    ICreationAudited, IModificationAudited where TId : notnull
{
    /// <summary>创建时由持久化适配填充的 UTC 时间点，业务不直接设置。</summary>
    public DateTimeOffset CreatedAt { get; private set; }
    /// <summary>创建时记录的主体标识，由持久化适配维护。</summary>
    public string? CreatedBy { get; private set; }
    /// <summary>最近修改的 UTC 时间点，首次修改前为空。</summary>
    public DateTimeOffset? ModifiedAt { get; private set; }
    /// <summary>最近修改的主体标识，由持久化适配维护。</summary>
    public string? ModifiedBy { get; private set; }
}

/// <summary>让不可变业务明细与变更凭证共享事实发生的原始时间点。</summary>
public interface IHasOccurrenceTime
{
    /// <summary>业务事实原始发生的 UTC 时间点，不应由投递重试时间替代。</summary>
    DateTimeOffset OccurredAt { get; }
}
