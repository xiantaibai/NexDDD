namespace NexDDD.Domain;

/// <summary>声明由持久化适配维护的乐观并发版本。</summary>
public interface IHasVersion
{
    long Version { get; }
}

/// <summary>声明数据所属租户，空值表示尚未分配。</summary>
public interface IHasTenant
{
    long? TenantId { get; }
}

/// <summary>声明逻辑删除状态，供查询过滤器识别。</summary>
public interface ISoftDelete
{
    bool IsDeleted { get; }
}

/// <summary>公开创建时的 UTC 时间点与操作主体标识。</summary>
public interface ICreationAudited
{
    DateTimeOffset CreatedAt { get; }
    string? CreatedBy { get; }
}

/// <summary>公开最后修改的 UTC 时间点与操作主体，尚未修改时为空。</summary>
public interface IModificationAudited
{
    DateTimeOffset? ModifiedAt { get; }
    string? ModifiedBy { get; }
}

/// <summary>为需要创建和修改审计的聚合预留持久化字段，不强制启用租户或软删除。</summary>
public abstract class AuditedAggregateRoot<TId>(TId id) : AggregateRoot<TId>(id),
    ICreationAudited, IModificationAudited where TId : notnull
{
    public DateTimeOffset CreatedAt { get; private set; }
    public string? CreatedBy { get; private set; }
    public DateTimeOffset? ModifiedAt { get; private set; }
    public string? ModifiedBy { get; private set; }
}

/// <summary>让不可变业务明细与变更凭证共享事实发生的原始时间点。</summary>
public interface IHasOccurrenceTime
{
    DateTimeOffset OccurredAt { get; }
}
