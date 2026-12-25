namespace NexDDD.Domain;

/// <summary>标识领域行为已经产生的本地业务事实。</summary>
public interface IDomainEvent;

/// <summary>供事件收集器按批取走待处理事件，普通实体也可独立实现。</summary>
public interface IDomainEventSource
{
    /// <summary>尚未移交给分发器的只读事件集合，不应由外部直接修改。</summary>
    IReadOnlyCollection<IDomainEvent> PendingEvents { get; }
    /// <summary>移交并移除当前待处理事件批次，后续新事件保留到下一批，防止重复收集。</summary>
    /// <returns>已经从来源移出的只读事件批次，无事件时为空集合。</returns>
    IReadOnlyList<IDomainEvent> TakeEvents();
}

/// <summary>为聚合根按产生顺序保存领域事件，分发和提交由外层协调。</summary>
/// <param name="id">调用方显式传入的稳定标识。</param>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public abstract class AggregateRoot<TId>(TId id) : Entity<TId>(id), IAggregateRoot<TId>, IDomainEventSource
    where TId : notnull
{
    private List<IDomainEvent>? _events;

    /// <summary>当前批次的只读事件视图，无事件时返回空集合。</summary>
    public IReadOnlyCollection<IDomainEvent> PendingEvents =>
        _events is null ? Array.Empty<IDomainEvent>() : _events.AsReadOnly();

    /// <summary>按产生顺序暂存领域事实，拒绝空事件；此操作只修改内存，不触发持久化或对外投递。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    protected void Raise(IDomainEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        (_events ??= []).Add(item);
    }

    /// <summary>移交当前批次并重置内部列表，返回只读视图，之后产生的事件进入新批次。</summary>
    /// <returns>已经从来源移出的只读事件批次，无事件时为空集合。</returns>
    public IReadOnlyList<IDomainEvent> TakeEvents()
    {
        var batch = _events;
        _events = null;
        return batch is null ? Array.Empty<IDomainEvent>() : batch.AsReadOnly();
    }
}

/// <summary>为长整型标识的聚合提供默认的事件收集能力。</summary>
/// <param name="id">调用方显式传入的稳定标识。</param>
public abstract class AggregateRoot(long id) : AggregateRoot<long>(id);
