namespace NexDDD.Domain;

/// <summary>提供应用层在创建实体前分配的标识，允许沿用业务自己的基类。</summary>
public interface IEntity<TId> where TId : notnull
{
    TId Id { get; }
}

/// <summary>标记聚合的写入入口，独立于是否收集领域事件。</summary>
public interface IAggregateRoot<TId> : IEntity<TId> where TId : notnull;

/// <summary>保存显式传入的实体标识，不依赖标识生成器或持久化服务。</summary>
public abstract class Entity<TId> : IEntity<TId> where TId : notnull
{
    protected Entity(TId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        Id = id;
    }

    public TId Id { get; }
}

/// <summary>为常用的长整型主键提供简化的实体基类。</summary>
public abstract class Entity(long id) : Entity<long>(id);
