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

/// <summary>在命令结束或显式保存前按批收集领域事实并处理后续事件。</summary>
public sealed class DomainEventQueue
{
    private readonly Queue<IDomainEvent> _events = new();
    private readonly List<IDomainEventSource> _sources = [];
    private bool _draining;

    /// <summary>队列已有事件或来源时需要排空；排空期间仍须进入原有重入检查。</summary>
    internal bool RequiresDrain => _draining || _events.Count != 0 || _sources.Count != 0;

    /// <summary>将显式领域事件加入队尾，等待外层排空时顺序处理，拒绝空事件。</summary>
    /// <param name="item">待登记、分发或处理的业务对象。</param>
    public void Enqueue(IDomainEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _events.Enqueue(item);
    }

    /// <summary>按对象引用登记事件来源，同一实例只跟踪一次，排空期间持续收集其新事件。</summary>
    /// <param name="source">需要跟踪的领域事件来源实例。</param>
    public void Track(IDomainEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sources.Contains(source, ReferenceEqualityComparer.Instance))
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
                foreach (var source in _sources)
                    foreach (var item in source.TakeEvents())
                        _events.Enqueue(item);
                if (!_events.TryDequeue(out var next))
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

    /// <summary>清空已排队事件和来源登记，不修改来源对象尚未移交的事件。</summary>
    public void Clear()
    {
        _sources.Clear();
        _events.Clear();
    }
}
