namespace NexDDD.Domain;

/// <summary>标识领域行为已经产生的本地业务事实。</summary>
public interface IDomainEvent;

/// <summary>供事件收集器按批取走待处理事件，普通实体也可独立实现。</summary>
public interface IDomainEventSource
{
    IReadOnlyCollection<IDomainEvent> PendingEvents { get; }
    IReadOnlyList<IDomainEvent> TakeEvents();
}

/// <summary>为聚合根按产生顺序保存领域事件，分发和提交由外层协调。</summary>
public abstract class AggregateRoot<TId>(TId id) : Entity<TId>(id), IAggregateRoot<TId>, IDomainEventSource
    where TId : notnull
{
    private List<IDomainEvent>? _events;

    public IReadOnlyCollection<IDomainEvent> PendingEvents =>
        _events is null ? Array.Empty<IDomainEvent>() : _events.AsReadOnly();

    protected void Raise(IDomainEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        (_events ??= []).Add(item);
    }

    /// <summary>移交当前批次，后续事件进入新批次，重复收集不会重复返回旧事件。</summary>
    public IReadOnlyList<IDomainEvent> TakeEvents()
    {
        var batch = _events;
        _events = null;
        return batch is null ? Array.Empty<IDomainEvent>() : batch.AsReadOnly();
    }
}

/// <summary>为长整型标识的聚合提供默认的事件收集能力。</summary>
public abstract class AggregateRoot(long id) : AggregateRoot<long>(id);
