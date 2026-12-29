using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Locking;

namespace NexDDD.Core.Tests;

/// <summary>通过公共命令入口校验进程内排队的隔离、容量、取消和重入边界。</summary>
public sealed class CommandQueueTests
{
    /// <summary>让每次请求独立选择资源及进入临界区后执行的操作。</summary>
    /// <param name="Key">等待许可的资源键。</param>
    /// <param name="Apply">取得许可后才能调用的业务委托。</param>
    private sealed record Write(string Key, Func<CancellationToken, Task<int>> Apply) : ICommand<int>;

    /// <summary>将实际调度结果传回测试，保证取消和失败完整穿透命令管线。</summary>
    private sealed class Handler : ICommandHandler<Write, int>
    {
        /// <summary>调用本次请求的业务委托，不捕获处理失败。</summary>
        /// <param name="command">已获得执行资格的请求。</param>
        /// <param name="ct">本次请求的取消信号。</param>
        /// <returns>业务委托的结果。</returns>
        public Task<int> HandleAsync(Write command, CancellationToken ct) => command.Apply(ct);
    }

    /// <summary>模拟每个请求的可信操作范围，同一账户号允许在不同范围并行。</summary>
    private sealed class Partition : IOperationScope
    {
        /// <summary>由测试在分发前确定的操作范围。</summary>
        public string Key { get; set; } = "A";
    }

    /// <summary>创建独立服务容器，校验队列只注册一次且不依赖持久化服务。</summary>
    /// <param name="waiting">每个资源可以等待的请求数。</param>
    /// <returns>由调用者释放的宿主，配置错误时直接失败。</returns>
    private static ServiceProvider Create(int waiting)
    {
        var services = new ServiceCollection();
        services.AddScoped<Partition>().AddScoped<IOperationScope>(sp => sp.GetRequiredService<Partition>());
        services.AddNexDDD().AddHandler<Handler>().AddCommandQueue<Write>(x => x.Key, waiting);
        var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        return host;
    }

    /// <summary>为每次独立请求创建独立作用域，避免共享作用域的并发保护影响排队验证。</summary>
    /// <param name="host">为同一命令共享资源队列的宿主。</param>
    /// <param name="request">待执行的写命令。</param>
    /// <param name="partition">请求的可信操作范围。</param>
    /// <param name="ct">允许取消等待或业务执行。</param>
    /// <returns>分发结果，队列满、处理失败和取消均向上传播。</returns>
    private static async Task<int> Send(ServiceProvider host, Write request, string partition = "A", CancellationToken ct = default)
    {
        await using var scope = host.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Partition>().Key = partition;
        return await scope.ServiceProvider.GetRequiredService<ICommandDispatcher>().SendAsync(request, ct);
    }

    /// <summary>阻塞一个账户，验证同键限流、取消归还名额、不同账户和范围不互相阻塞。</summary>
    /// <returns>所有独立请求结束后完成，超时表示可能存在死锁。</returns>
    [Fact]
    public async Task CapacityAndCancellationAreIsolatedByScopeAndResource()
    {
        await using var host = Create(1);
        await using var other = Create(0);
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(5);
        var first = Send(host, new Write("1", ct =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(limit, ct);
        }));
        await entered.Task.WaitAsync(limit);
        var calls = 0;
        var next = new Write("1", _ => Task.FromResult(Interlocked.Increment(ref calls)));
        Task<int> replacement;
        try
        {
            var waiting = Send(host, next, ct: stop.Token);
            Assert.False(waiting.IsCompleted);
            await Assert.ThrowsAsync<LockUnavailableException>(() => Send(host, next).WaitAsync(limit));
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(limit));
            Assert.Equal(0, calls);
            replacement = Send(host, next);
            Assert.False(replacement.IsCompleted);
            Assert.Equal(1, await Send(host, next with { Key = "2" }).WaitAsync(limit));
            Assert.Equal(2, await Send(host, next, "B").WaitAsync(limit));
            Assert.Equal(3, await Send(other, next).WaitAsync(limit));
        }
        finally { release.TrySetResult(0); }
        Assert.Equal(0, await first);
        Assert.Equal(4, await replacement.WaitAsync(limit));
    }

    /// <summary>验证业务失败释放许可，同一作用域的子命令不会等待父命令持有的资源。</summary>
    /// <returns>根命令及其子命令执行结束后完成。</returns>
    [Fact]
    public async Task FailureReleasesPermitAndNestedCommandDoesNotWaitOnItself()
    {
        await using var host = Create(0);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Send(host, new Write("1", _ => throw new InvalidOperationException("模拟处理失败"))));
        await Assert.ThrowsAsync<ArgumentException>(() => Send(host, new Write(" ", _ => Task.FromResult(0))));
        await using var scope = host.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
        var inner = new Write("1", _ => Task.FromResult(7));
        var outer = new Write("1", ct => dispatcher.SendAsync(inner, ct));
        Assert.Equal(7, await dispatcher.SendAsync(outer).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>无效容量、非命令类型和重复策略应在启动阶段明确报错。</summary>
    [Fact]
    public void RejectInvalidRegistrations()
    {
        var builder = new ServiceCollection().AddNexDDD();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddCommandQueue<Write>(x => x.Key, -1));
        Assert.Throws<ArgumentException>(() => builder.AddCommandQueue<string>(x => x));
        builder.AddCommandQueue<Write>(x => x.Key);
        Assert.Throws<InvalidOperationException>(() => builder.AddCommandQueue<Write>(x => x.Key));
    }
}
