using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.Core.Tests;

/// <summary>核对同一批次的来源去重、顺序和追加事件，保护收集器的直接遍历路径。</summary>
public sealed class EventBatchTests
{
    /// <summary>来源较多时仍按对象引用和首次登记顺序交付。清空后同一组对象可以按新顺序登记。</summary>
    /// <returns>验证两次排空都没有按业务相等性合并，也没有重复投递。</returns>
    [Fact]
    public async Task ManySourcesRetainReferenceOrderAcrossDrains()
    {
        var sources = Enumerable.Range(0, 40).Select(_ => new Source(1)).ToArray();
        var queue = new DomainEventQueue();
        foreach (var indices in new[] { Enumerable.Range(0, 40), Enumerable.Range(0, 40).Reverse() })
        {
            var sink = new Sink(new Source(2));
            foreach (var index in indices)
            {
                sources[index].Append(index);
                queue.Track(sources[index]);
            }
            foreach (var source in sources) queue.Track(source);
            await queue.DrainAsync(sink);
            Assert.Equal(indices, sink.Numbers);
            Assert.All(sources, source => Assert.Equal(sources[0].Collections, source.Collections));
        }
    }

    /// <summary>覆盖单条和多条父批次。内层保存只能看到回调新加入的事件，父批剩余项仍归外层。</summary>
    /// <param name="multiple">为真时父批有两条事件，否则只有一条。</param>
    /// <returns>验证保存、派生事件和父批恢复的实际顺序。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSaveDrainsOnlyTheNewBatch(bool multiple)
    {
        var queue = new DomainEventQueue();
        var sink = new SavingSink(queue);
        queue.Enqueue(new Change(1));
        if (multiple) queue.Enqueue(new Change(2));
        await sink.SaveAsync(default);
        Assert.Equal(multiple ? new[] { 0, 1, 0, 3, 4, 2 } : [0, 1, 0, 3, 4], sink.Log);
    }

    /// <summary>单条事件不断派生下一批时，计数跨批累计。失败后同一队列必须可以安全复用。</summary>
    /// <returns>核对上限没有多发一条，并验证后续新操作不继承失败计数。</returns>
    [Fact]
    public async Task SingleItemBatchesShareLimitAndResetAfterFailure()
    {
        var queue = new DomainEventQueue();
        var sink = new SavingSink(queue);
        queue.Enqueue(new Change(5));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => sink.SaveAsync(default));
        Assert.Contains("1024", failure.Message);
        Assert.Equal(1024, sink.Log.Count(n => n == 5));
        sink.Log.Clear();
        queue.Enqueue(new Change(6));
        await sink.SaveAsync(default);
        Assert.Equal([0, 6], sink.Log);
    }

    /// <summary>隔离队列算法，记录保存边界并在订阅期间重入保存或追加后续事件。</summary>
    /// <param name="queue">父子保存共享的事件队列。</param>
    private sealed class SavingSink(DomainEventQueue queue) : IDomainEventDispatcher
    {
        /// <summary>用零表示保存，其余数字表示事件或回调结束。</summary>
        internal List<int> Log { get; } = [];

        /// <summary>把保存记入日志，取消或超过事件上限时向父调用传播失败。</summary>
        /// <param name="ct">由父调用传递的取消信号。</param>
        /// <returns>当前批次和新增批次全部交付后完成的任务。</returns>
        internal Task SaveAsync(CancellationToken ct) => queue.DrainAfterSaveAsync(this, static () => { },
            _ => { Log.Add(0); return Task.CompletedTask; }, ct);

        /// <summary>第一条事件等待子保存，第五号事件每次追加一条以验证跨批限制。</summary>
        /// <param name="item">由当前队列移交的测试事件。</param>
        /// <param name="ct">子保存共享的取消信号。</param>
        /// <returns>在异步恢复并完成派生处理后返回，失败传播给外层。</returns>
        public async Task DispatchAsync(IDomainEvent item, CancellationToken ct)
        {
            var number = ((Change)item).Number;
            Log.Add(number);
            if (number == 1)
            {
                queue.Enqueue(new Change(3));
                await Task.Yield();
                await SaveAsync(ct);
                Log.Add(4);
            }
            if (number == 5) queue.Enqueue(item);
        }
    }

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
