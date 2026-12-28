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
    private bool _draining;
    private int _dispatched;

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
        foreach (var tracked in _sources)
            if (ReferenceEquals(tracked, source)) return;
        _sources.Add(source);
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
                if (!first && _events is not { Count: > 0 } && _sources?.Any(source => source.PendingEvents.Count != 0) != true)
                    return;
                await save(ct);
                first = false;
                Collect();
                if (_events is not { Count: > 0 })
                    return;

                // 先移走整批，事件内的命令可能在当前订阅者返回之前再次保存。
                var batch = _events.ToArray();
                _events.Clear();
                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (++_dispatched > 1024)
                        throw new InvalidOperationException("领域事件超过 1024 条，请检查事件循环。");
                    await dispatcher.DispatchAsync(item, ct);
                }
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
        _events?.Clear();
    }
}
