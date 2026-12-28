using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.Core.Tests;

/// <summary>核对同一批次的来源去重、顺序和追加事件，保护收集器的直接遍历路径。</summary>
public sealed class EventBatchTests
{
    /// <summary>同一来源只登记一次。业务值相等的不同实例仍须交付各自的事件。</summary>
    /// <returns>确认回调追加的事件在已有批次后交付且第二次排空不重复的任务。</returns>
    [Fact]
    public async Task EqualSourcesStayDistinctAndNewEventsFollowTheBatch()
    {
        var queue = new DomainEventQueue();
        var first = new Source(1);
        var second = new Source(1);
        first.Append(1);
        first.Append(2);
        second.Append(3);
        var sink = new Sink(first);
        queue.Track(first);
        queue.Track(first);
        queue.Track(second);
        await queue.DrainAsync(sink);
        Assert.Equal([1, 2, 3, 4], sink.Numbers);
        Assert.Equal(first.Collections, second.Collections);
        Assert.Empty(first.PendingEvents);
        Assert.Empty(second.PendingEvents);
        await queue.DrainAsync(sink);
        Assert.Equal([1, 2, 3, 4], sink.Numbers);
    }

    /// <summary>用编号核对各来源事件的实际投递顺序。</summary>
    /// <param name="Number">进入断言的批次序号。</param>
    private sealed record Change(int Number) : IDomainEvent;

    /// <summary>模拟业务标识相同的两个独立来源，使用标识相等而非引用相等。</summary>
    /// <param name="id">供业务相等比较使用的标识。</param>
    private sealed class Source(long id) : AggregateRoot(id), IDomainEventSource
    {
        /// <summary>来源被收集的次数，同一引用重复登记不能增加调用次数。</summary>
        internal int Collections { get; private set; }

        /// <summary>记录收集次数并交出基类保存的完整事件批次。</summary>
        IReadOnlyList<IDomainEvent> IDomainEventSource.TakeEvents()
        {
            Collections++;
            return TakeEvents();
        }

        /// <summary>向当前待发批次追加指定编号。</summary>
        internal void Append(int number) => Raise(new Change(number));

        /// <summary>比较业务标识，让测试可以识别按值丢弃来源的错误。</summary>
        public override bool Equals(object? obj) => obj is Source source && source.Id == Id;

        /// <summary>相同标识返回相同散列值。</summary>
        public override int GetHashCode() => Id.GetHashCode();
    }

    /// <summary>记录交付顺序，并在第一次处理时让已登记的来源产生新事件。</summary>
    /// <param name="source">需要在下一轮继续收集的来源。</param>
    private sealed class Sink(Source source) : IDomainEventDispatcher
    {
        /// <summary>按到达顺序记录的事件编号。</summary>
        internal List<int> Numbers { get; } = [];

        /// <summary>收到取消时立即退出，第一条事件触发一次新的领域行为。</summary>
        public Task DispatchAsync(IDomainEvent item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Numbers.Add(((Change)item).Number);
            if (Numbers.Count == 1) source.Append(4);
            return Task.CompletedTask;
        }
    }
}
