using NexDDD.Domain;

namespace NexDDD.DomainEvents;

/// <summary>处理进程内领域事实，多个订阅者逐个等待。</summary>
public interface IDomainEventHandler<TEvent> where TEvent : IDomainEvent
{
    Task HandleAsync(TEvent item, CancellationToken ct);
}

/// <summary>将单个领域事件交给当前作用域的订阅者。</summary>
public interface IDomainEventDispatcher
{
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

    public void Enqueue(IDomainEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _events.Enqueue(item);
    }

    public void Track(IDomainEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sources.Contains(source, ReferenceEqualityComparer.Instance))
            _sources.Add(source);
    }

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
            Clear();
            _draining = false;
        }
    }

    /// <summary>工作单元放弃本次执行时丢弃尚未提交的本地事件。</summary>
    public void Clear()
    {
        _sources.Clear();
        _events.Clear();
    }
}
