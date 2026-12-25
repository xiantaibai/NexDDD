namespace NexDDD.Domain;

/// <summary>提供应用层在创建实体前分配的标识，允许沿用业务自己的基类。</summary>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IEntity<TId> where TId : notnull
{
    /// <summary>应用在创建实体前显式分配的标识，创建后保持稳定。</summary>
    TId Id { get; }
}

/// <summary>标记聚合的写入入口，独立于是否收集领域事件。</summary>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IAggregateRoot<TId> : IEntity<TId> where TId : notnull;

/// <summary>保存显式传入的实体标识，不依赖标识生成器或持久化服务。</summary>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public abstract class Entity<TId> : IEntity<TId> where TId : notnull
{
    /// <summary>保存应用显式分配的实体标识并拒绝空引用，不隐式调用标识生成器。</summary>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    protected Entity(TId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        Id = id;
    }

    /// <summary>构造时保存的实体标识，基类不负责生成或更换标识。</summary>
    public TId Id { get; }
}

/// <summary>为常用的长整型主键提供简化的实体基类。</summary>
/// <param name="id">调用方显式传入的稳定标识。</param>
public abstract class Entity(long id) : Entity<long>(id);
