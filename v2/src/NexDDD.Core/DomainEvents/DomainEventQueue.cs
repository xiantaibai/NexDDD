using NexDDD.Domain;

namespace NexDDD.DomainEvents;

/// <summary>处理进程内领域事实，多个订阅者逐个等待。</summary>
/// <typeparam name="TEvent">需要分发的领域事件类型。</typeparam>
public interface IDomainEventHandler<TEvent> where TEvent : IDomainEvent
{
    /// <summary>处理当前进程内的一条领域事实，产生的本地变更交由当前工作单元统一保存。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task HandleAsync(TEvent item, CancellationToken ct);
}

/// <summary>将单个领域事件交给当前作用域的订阅者。</summary>
public interface IDomainEventDispatcher
{
    /// <summary>把一条领域事件交给当前作用域内的订阅者，等待全部顺序处理完成。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task DispatchAsync(IDomainEvent item, CancellationToken ct = default);
}

/// <summary>按批移交领域事实，隔离尚未分发的外层事件与命令产生的内层事件。</summary>
public sealed class DomainEventQueue
{
    // 没有产生事件的读写请求无需分配队列和聚合列表。
    private Queue<IDomainEvent>? _events;
    private List<IDomainEventSource>? _sources;
    private HashSet<IDomainEventSource>? _sourceIndex;
    private bool _draining;
    private int _dispatched;

    /// <summary>调试手动登记时按引用检查事件来源，不读取或移除待处理事件。EF 保存前可能尚未发现来源。</summary>
    /// <param name="source">要核对的聚合实例，不能为空。</param>
    /// <returns>事件队列仍持有该来源时返回真，排空后返回假。</returns>
    public bool IsTracked(IDomainEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_sourceIndex != null) return _sourceIndex.Contains(source);
        if (_sources != null)
            foreach (var tracked in _sources)
                if (ReferenceEquals(tracked, source)) return true;
        return false;
    }

    /// <summary>队列已有事件或来源时需要排空；排空期间仍须进入原有重入检查。</summary>
    internal bool RequiresDrain => _draining || _events is { Count: > 0 } || _sources is { Count: > 0 };

    /// <summary>将显式领域事件加入队尾，等待外层排空时顺序处理，拒绝空事件。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    public void Enqueue(IDomainEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        (_events ??= new()).Enqueue(item);
    }

    /// <summary>按对象引用登记事件来源，同一实例只跟踪一次，排空期间持续收集其新事件。</summary>
    /// <param name="source">需要跟踪的领域事件来源实例。</param>
    public void Track(IDomainEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _sources ??= [];
        // 小批量按引用直接查找。大批量重复发现跟踪实体时保留插入顺序，用引用索引去重。
        if (_sourceIndex != null || _sources.Count >= 16)
        {
            _sourceIndex ??= new HashSet<IDomainEventSource>(_sources, ReferenceEqualityComparer.Instance);
            if (_sourceIndex.Add(source)) _sources.Add(source);
            return;
        }
        if (!IsTracked(source)) _sources.Add(source);
    }

    /// <summary>循环发现来源并逐条分发，连同处理器产生的新事件一并排空；拒绝重入并用数量上限阻断事件循环。</summary>
    /// <remarks>成功与失败都会清空本队列及来源登记；已从来源移交的事件不会自动恢复，失败重试应重新建立业务执行范围。</remarks>
    /// <param name="dispatcher">在当前作用域逐个调用订阅者的领域事件分发器。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <param name="limit">本轮最多处理的事件数量，默认 1024，必须为正数。</param>
    /// <param name="discoverSources">每轮收集前发现新事件来源的可选回调。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public async Task DrainAsync(IDomainEventDispatcher dispatcher, CancellationToken ct = default,
        int limit = 1024, Action? discoverSources = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (_draining)
            throw new InvalidOperationException("事件回调中禁止重入分发或保存。");

        _draining = true;
        try
        {
            var count = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                discoverSources?.Invoke();
                // 每轮重新收集，才能发现订阅者刚创建的对象以及后续产生的事件。
                Collect();
                if (_events is null || !_events.TryDequeue(out var next))
                    break;
                if (++count > limit)
                    throw new InvalidOperationException($"领域事件超过 {limit} 条，请检查事件循环。");
                await dispatcher.DispatchAsync(next, ct);
            }
        }
        finally
        {
            // 失败后的重试重新建立业务范围，不保留半轮执行的队列进度。
            Clear();
            _draining = false;
        }
    }

    /// <summary>将登记来源的事实移交到队尾，已移交的事实不会在内层保存时重复出现。</summary>
    private void Collect()
    {
        if (_sources is null) return;
        foreach (var source in _sources)
        {
            var batch = source.TakeEvents();
            for (var index = 0; index < batch.Count; index++)
                (_events ??= new()).Enqueue(batch[index]);
        }
    }

    /// <summary>批次保存后检查来源是否又积累了事件，避免为每轮空检查创建枚举器。</summary>
    /// <returns>已有任意待移交的来源事件时为真。</returns>
    private bool HasPendingSources()
    {
        if (_sources is null) return false;
        foreach (var source in _sources)
            if (source.PendingEvents.Count != 0) return true;
        return false;
    }

    /// <summary>供事务提供程序先保存再分发。嵌套命令只接手新事件，父批次保留在原调用中等待继续。</summary>
    /// <param name="dispatcher">当前作用域的顺序分发器。</param>
    /// <param name="discoverSources">写入前登记本批来源，包含删除后会脱离跟踪的实体。</param>
    /// <param name="save">将本批变更写入当前事务的回调，不可自行提交事务。</param>
    /// <param name="ct">保存和分发共用的取消信号。</param>
    /// <returns>所有本地事件处理完毕时完成。最后的无事件变更由调用方与关键参与者一起保存。</returns>
    public async Task DrainAfterSaveAsync(IDomainEventDispatcher dispatcher,
        Action discoverSources, Func<CancellationToken, Task> save, CancellationToken ct)
    {
        var outer = !_draining;
        var first = true;
        _draining = true;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                discoverSources();
                // 首批先写入。若订阅者只追加了无事件的流水，保留给本次命令的收尾保存。
                if (!first && _events is not { Count: > 0 } && !HasPendingSources())
                    return;
                await save(ct);
                first = false;
                Collect();
                if (_events is not { Count: > 0 })
                    return;

                // 单条直接出队。多条时把剩余队列留在当前调用栈上，子保存只能读到新队列。
                var item = _events.Dequeue();
                var batch = _events.Count == 0 ? null : _events;
                if (batch != null) _events = null;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if (++_dispatched > 1024)
                        throw new InvalidOperationException("领域事件超过 1024 条，请检查事件循环。");
                    await dispatcher.DispatchAsync(item, ct);
                }
                while (batch != null && batch.TryDequeue(out item));
                // 没有追加事件时复用已排空的队列，避免下一批重新分配数组。
                _events ??= batch;
            }
        }
        finally
        {
            if (outer)
            {
                _dispatched = 0;
                _draining = false;
                Clear();
            }
        }
    }

    /// <summary>清空已排队事件和来源登记，不修改来源对象尚未移交的事件。</summary>
    public void Clear()
    {
        _sources?.Clear();
        _sourceIndex?.Clear();
        _events?.Clear();
    }
}
