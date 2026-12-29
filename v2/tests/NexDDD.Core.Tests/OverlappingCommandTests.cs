using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.Core.Tests;

/// <summary>在调用方与处理器之间设置确定的挂起点，核对独立命令不会误用同一事件队列。</summary>
public sealed class OverlappingCommandTests
{
    /// <summary>第一条命令挂起后，另一条独立写入不得返回成功，也不能污染原命令的事件。</summary>
    /// <param name="cancel">为真时取消第一条命令，否则验证其事件照常交付。</param>
    /// <returns>两次命令结束后检查事件及作用域复用结果的任务。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectOverlapBeforeTheHandlerAndKeepOwnerEvents(bool cancel)
    {
        var services = new ServiceCollection();
        services.AddScoped<Journal>();
        services.AddNexDDD().AddHandler<Writer>();
        await using var root = services.BuildServiceProvider(true);
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var log = scope.ServiceProvider.GetRequiredService<Journal>();
        using var stop = new CancellationTokenSource();
        var pending = bus.SendAsync(new Write(1), stop.Token);
        try
        {
            await log.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new Write(2)));
            Assert.Contains("NEX1004", failure.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.DispatchAsync(new Written(2)));
            // 没有订阅者也必须拒绝并发分发，不能绕过作用域保护。
            var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.DispatchAsync(new Unhandled()));
            Assert.Contains("NEX1004", empty.Message);
            Assert.Equal([1], log.Started);
            Assert.Empty(log.Delivered);
            if (cancel) stop.Cancel();
        }
        finally
        {
            log.Release.TrySetResult();
        }
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else Assert.Equal(1, await pending);
        Assert.Equal(3, await bus.SendAsync(new Write(3)));
        Assert.Equal(cancel ? new[] { 3 } : [1, 3], log.Delivered);
    }

    /// <summary>前一次成功返回时遗留的逻辑上下文，不能被当成下一次挂起命令的合法子调用。</summary>
    /// <returns>核对旧上下文被拒绝且新命令仍能交付自己的事件。</returns>
    [Fact]
    public async Task CapturedContextCannotReenterTheNextOwner()
    {
        var services = new ServiceCollection();
        services.AddScoped<Journal>();
        services.AddNexDDD().AddHandler<Writer>();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var log = scope.ServiceProvider.GetRequiredService<Journal>();
        await bus.SendAsync(new Write(5));
        var pending = bus.SendAsync(new Write(1));
        try
        {
            await log.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<int>? stale = null;
            ExecutionContext.Run(log.Previous!, _ => stale = bus.SendAsync(new Write(2)), null);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => stale!);
            Assert.Contains("NEX1004", failure.Message);
        }
        finally
        {
            log.Release.SetResult();
            await pending;
        }
        Assert.Equal([5, 1], log.Started);
        Assert.Equal([5, 1], log.Delivered);
    }

    /// <summary>无订阅者时仍需保护分发入口的并发和深度边界。</summary>
    private sealed record Unhandled : IDomainEvent;

    /// <summary>同一父命令等待期间可以顺序嵌套，但两个兄弟调用不能同时写入。</summary>
    /// <returns>检查异步嵌套完成、兄弟调用被拒绝且最终按顺序交付的任务。</returns>
    [Fact]
    public async Task AwaitedChildrenMayNestButSiblingsCannotOverlap()
    {
        var services = new ServiceCollection();
        services.AddScoped<Journal>();
        services.AddNexDDD().AddHandler<Writer>();
        await using var root = services.BuildServiceProvider(true);
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(4, await bus.SendAsync(new Write(4)));
        var log = scope.ServiceProvider.GetRequiredService<Journal>();
        Assert.Equal([4, 1, 3], log.Started);
        Assert.Equal([4, 1, 3], log.Delivered);
    }

    /// <summary>区分需要挂起、直接完成或嵌套调用的写入。</summary>
    /// <param name="Id">本次调用的业务标识。</param>
    private sealed record Write(int Id) : ICommand<int>;

    /// <summary>携带写入标识，便于检测漏发和重复分发。</summary>
    /// <param name="Id">已写入的业务标识。</param>
    private sealed record Written(int Id) : IDomainEvent;

    /// <summary>记录命令执行、等待点与已交付事件，供同一作用域内的处理器共享。</summary>
    private sealed class Journal
    {
        /// <summary>已进入处理器的命令。</summary>
        public List<int> Started { get; } = [];
        /// <summary>订阅者实际收到的事件。</summary>
        public List<int> Delivered { get; } = [];
        /// <summary>上一条同步命令在处理器中捕获的调用链，用于模拟延迟到达的旧任务。</summary>
        internal ExecutionContext? Previous { get; set; }
        /// <summary>第一条写入已登记事件。</summary>
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>通知挂起命令可以继续执行。</summary>
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>通过真实调度器登记事件并模拟不同调用链的写入。</summary>
    /// <param name="queue">作用域的事件队列。</param>
    /// <param name="log">当前操作的观测记录。</param>
    /// <param name="bus">用于验证嵌套调用的真实分发器。</param>
    private sealed class Writer(DomainEventQueue queue, Journal log, IDispatcher bus)
        : ICommandHandler<Write, int>, IDomainEventHandler<Written>
    {
        /// <summary>先登记事件再等待，取消后由外层清理队列，兄弟写入必须在进入前被拒绝。</summary>
        /// <param name="command">待记录的写入。</param>
        /// <param name="ct">控制等待的取消信号。</param>
        /// <returns>成功写入的标识，取消或并发冲突时失败。</returns>
        public async Task<int> HandleAsync(Write command, CancellationToken ct)
        {
            log.Started.Add(command.Id);
            queue.Enqueue(new Written(command.Id));
            if (command.Id == 5) log.Previous = ExecutionContext.Capture();
            if (command.Id == 1)
            {
                log.Ready.SetResult();
                await log.Release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            if (command.Id == 4)
            {
                await Task.Yield();
                var child = bus.SendAsync(new Write(1), ct);
                try
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new Write(2), ct));
                }
                finally
                {
                    log.Release.TrySetResult();
                }
                await child;
                await bus.SendAsync(new Write(3), ct);
                Assert.Empty(log.Delivered);
            }
            return command.Id;
        }

        /// <summary>记录实际到达的事件，不生成后续事件。</summary>
        /// <param name="item">当前事件快照。</param>
        /// <param name="ct">交付前检查取消状态。</param>
        /// <returns>记录完成的任务。</returns>
        public Task HandleAsync(Written item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            log.Delivered.Add(item.Id);
            return Task.CompletedTask;
        }
    }
}
