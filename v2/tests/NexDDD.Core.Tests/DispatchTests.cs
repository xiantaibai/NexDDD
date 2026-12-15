using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.Core.Tests;

/// <summary>验证作用域中的分发、嵌套、顺序、异常和取消边界。</summary>
public sealed class DispatchTests
{
    [Fact]
    public async Task BehaviorsPreserveRegistrationOrderAndFilterByRequestKind()
    {
        var builder = Setup().AddHandlersFrom(typeof(DispatchTests).Assembly)
            .AddBehavior(typeof(Common<,>)).AddCommandBehavior(typeof(WriteOnly<,>))
            .AddBehavior(typeof(Last<,>)).AddQueryBehavior(typeof(ReadOnlyStep<,>));
        using var host = builder.Services.BuildServiceProvider();
        var dispatcher = host.GetRequiredService<IDispatcher>();
        var log = host.GetRequiredService<List<string>>();
        Assert.Same(dispatcher, host.GetRequiredService<ICommandDispatcher>());
        Assert.Same(dispatcher, host.GetRequiredService<IQueryDispatcher>());
        Assert.Equal(7, await dispatcher.SendAsync(new Save()));
        Assert.Equal("A B C save -C -B -A", string.Join(' ', log));
        log.Clear();
        Assert.Equal(8, await dispatcher.QueryAsync(new Read()));
        Assert.Equal("A C D read -D -C -A", string.Join(' ', log));
    }

    [Fact]
    public async Task NestedCommandDefersEventsAndEachHandlerIsAwaited()
    {
        var builder = Setup().AddHandler<Handlers>().AddHandler<First>().AddHandler<Second>();
        using var host = builder.Services.BuildServiceProvider();
        await host.GetRequiredService<IDispatcher>().SendAsync(new Outer());
        Assert.Equal("inner outer first start first end second follow",
            string.Join(' ', host.GetRequiredService<List<string>>()));
    }

    [Fact]
    public void DuplicateCommandsAndInvalidBehaviorsFailAtRegistration()
    {
        var builder = Setup().AddHandler<Handlers>();
        Assert.Throws<InvalidOperationException>(() => builder.AddHandler<Handlers>());
        Assert.Throws<ArgumentException>(() => builder.AddBehavior(typeof(string)));
    }

    [Fact]
    public async Task CancellationStopsOtherSubscribersAndClearsPendingEvents()
    {
        var builder = Setup().AddHandler<Handlers>().AddHandler<First>().AddHandler<Second>();
        using var host = builder.Services.BuildServiceProvider();
        var dispatcher = host.GetRequiredService<IDispatcher>();
        using var cancel = new CancellationTokenSource();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => dispatcher.SendAsync(new Inner(cancel), cancel.Token));
        Assert.Equal(cancel.Token, ex.CancellationToken);
        Assert.Equal(7, await dispatcher.SendAsync(new Save()));
        Assert.Equal("inner first start first end save", string.Join(' ', host.GetRequiredService<List<string>>()));
    }

    [Fact]
    public async Task EventLoopHasABoundAndFailurePropagates()
    {
        var builder = Setup().AddHandler<Loop>();
        using var host = builder.Services.BuildServiceProvider();
        var queue = host.GetRequiredService<DomainEventQueue>();
        var dispatcher = host.GetRequiredService<IDispatcher>();
        queue.Enqueue(new Repeat());
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.DrainAsync(dispatcher, limit: 3));
        await queue.DrainAsync(dispatcher);
    }

    private static INexDddBuilder Setup() => new ServiceCollection().AddScoped<List<string>>().AddNexDDD();

    /// <summary>表示有业务结果的写操作。</summary>
    private sealed record Save : ICommand<int>;
    /// <summary>表示只读请求。</summary>
    private sealed record Read : IQuery<int>;
    /// <summary>触发无返回值的嵌套命令。</summary>
    private sealed record Outer : ICommand;
    /// <summary>在内部命令中登记领域事实。</summary>
    private sealed record Inner(CancellationTokenSource? Cancel = null) : ICommand;
    /// <summary>由多个订阅者消费的首个事实。</summary>
    private sealed record Started(CancellationTokenSource? Cancel) : IDomainEvent;
    /// <summary>由首个订阅者产生的后续事实。</summary>
    private sealed record Follow : IDomainEvent;
    /// <summary>用于模拟事件循环。</summary>
    private sealed record Repeat : IDomainEvent;

    /// <summary>将多类请求转成可断言的调用记录。</summary>
    private sealed class Handlers(List<string> log, DomainEventQueue queue, ICommandDispatcher commands)
        : ICommandHandler<Save, int>, IQueryHandler<Read, int>, ICommandHandler<Inner>, ICommandHandler<Outer>
    {
        public Task<int> HandleAsync(Save command, CancellationToken ct)
        {
            log.Add("save");
            return Task.FromResult(7);
        }

        public Task<int> HandleAsync(Read query, CancellationToken ct)
        {
            log.Add("read");
            return Task.FromResult(8);
        }

        public Task HandleAsync(Inner command, CancellationToken ct)
        {
            log.Add("inner");
            queue.Enqueue(new Started(command.Cancel));
            return Task.CompletedTask;
        }

        public async Task HandleAsync(Outer command, CancellationToken ct)
        {
            await commands.SendAsync(new Inner(), ct);
            log.Add("outer");
        }
    }

    /// <summary>在异步工作结束前登记下一轮事件。</summary>
    private sealed class First(List<string> log, DomainEventQueue queue) : IDomainEventHandler<Started>
    {
        public async Task HandleAsync(Started item, CancellationToken ct)
        {
            log.Add("first start");
            queue.Enqueue(new Follow());
            await Task.Yield();
            log.Add("first end");
            item.Cancel?.Cancel();
        }
    }

    /// <summary>记录第二个订阅者及下一轮事件的先后顺序。</summary>
    private sealed class Second(List<string> log) : IDomainEventHandler<Started>, IDomainEventHandler<Follow>
    {
        public Task HandleAsync(Started item, CancellationToken ct)
        {
            log.Add("second");
            return Task.CompletedTask;
        }

        public Task HandleAsync(Follow item, CancellationToken ct)
        {
            log.Add("follow");
            return Task.CompletedTask;
        }
    }

    /// <summary>持续产生同类事件以触发循环保护。</summary>
    private sealed class Loop(DomainEventQueue queue) : IDomainEventHandler<Repeat>
    {
        public Task HandleAsync(Repeat item, CancellationToken ct)
        {
            queue.Enqueue(item);
            return Task.CompletedTask;
        }
    }

    /// <summary>在调用前后分别记录行为名称。</summary>
    private abstract class Step<T, R>(List<string> log, string name) : IBehavior<T, R>
    {
        public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
        {
            log.Add(name);
            var result = await next(ct);
            log.Add("-" + name);
            return result;
        }
    }

    /// <summary>记录最外层通用行为。</summary>
    private sealed class Common<T, R>(List<string> log) : Step<T, R>(log, "A");
    /// <summary>只记录写请求经过的行为。</summary>
    private sealed class WriteOnly<T, R>(List<string> log) : Step<T, R>(log, "B"), ICommandBehavior<T, R> where T : ICommand<R>;
    /// <summary>记录最后登记的通用行为。</summary>
    private sealed class Last<T, R>(List<string> log) : Step<T, R>(log, "C");
    /// <summary>只记录查询经过的行为。</summary>
    private sealed class ReadOnlyStep<T, R>(List<string> log) : Step<T, R>(log, "D"), IQueryBehavior<T, R> where T : IQuery<R>;
}
