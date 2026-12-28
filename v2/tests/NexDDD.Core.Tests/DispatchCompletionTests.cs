using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.Auditing;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;

namespace NexDDD.Core.Tests;

/// <summary>检查同步完成时能复用原有任务，真正挂起时仍等待处理器并保留异常、取消与作用域边界。</summary>
public sealed class DispatchCompletionTests
{
    /// <summary>作用域内的审计写入仍可能使用业务资源，在它完成前拒绝第二条独立命令。</summary>
    /// <returns>确认冲突不会进入审计或提前释放作用域的任务。</returns>
    [Fact]
    public async Task AuditIsInsideTheExclusiveWrite()
    {
        var audit = new Audit();
        var services = new ServiceCollection();
        services.AddSingleton<IOperationAuditStore>(audit);
        services.AddNexDDD().AddHandler<Handler>();
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var request = new Write(Task.FromResult(new object()));
        var first = dispatcher.SendAsync(request);
        try
        {
            await audit.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(request));
            Assert.Contains("NEX1004", error.Message);
            Assert.Equal(1, audit.Count);
        }
        finally
        {
            audit.Release.SetResult();
            await first;
        }
        await dispatcher.SendAsync(request);
        Assert.Equal(2, audit.Count);
    }

    /// <summary>在第一次命令审计时挂起，后续请求即使误入也不会阻塞测试。</summary>
    private sealed class Audit : IOperationAuditStore
    {
        /// <summary>记录已进入审计的命令数。</summary>
        internal int Count { get; private set; }
        /// <summary>第一条命令到达审计的信号。</summary>
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>测试允许审计结束的信号。</summary>
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>只等待首次写入的释放信号，让并发调用错误可被观察。</summary>
        public Task RecordAsync(OperationAudit entry, CancellationToken ct)
        {
            if (++Count != 1) return Task.CompletedTask;
            Started.SetResult();
            return Release.Task;
        }
    }

    /// <summary>独立的读写请求共享处理器实现，均不应再为同步成功的结果创建任务。</summary>
    /// <param name="listen">为真时显式开启追踪，覆盖包含诊断与普通审计的调用路径。</param>
    /// <returns>等待作用域释放以及同步结果检查结束的任务。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedResultsNeedNoSecondTask(bool listen)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NexDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        if (listen) ActivitySource.AddActivityListener(listener);
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var expected = Task.FromResult(new object());
        Assert.Same(expected, dispatcher.SendAsync(new Write(expected)));
        Assert.Same(expected, dispatcher.QueryAsync(new Read(expected)));
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = dispatcher.SendAsync(new Write(pending.Task));
        Assert.False(command.IsCompleted);
        pending.SetException(new FormatException());
        await Assert.ThrowsAsync<FormatException>(() => command);
        Assert.Same(expected, dispatcher.SendAsync(new Write(expected)));
        var cancelled = new CancellationToken(true);
        var query = dispatcher.QueryAsync(new Read(Task.FromCanceled<object>(cancelled)));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        Assert.Equal(cancelled, error.CancellationToken);
    }

    /// <summary>携带可控制完成状态的写请求。</summary>
    /// <param name="Result">本次处理器交给分发器的任务。</param>
    private sealed record Write(Task<object> Result) : ICommand<object>;

    /// <summary>携带可控制完成状态的读请求。</summary>
    /// <param name="Result">本次处理器交给分发器的任务。</param>
    private sealed record Read(Task<object> Result) : IQuery<object>;

    /// <summary>只返回请求携带的任务，便于分辨框架引入的额外任务。</summary>
    private sealed class Handler : ICommandHandler<Write, object>, IQueryHandler<Read, object>
    {
        /// <summary>向命令管线交付指定任务，完成时机由测试控制。</summary>
        public Task<object> HandleAsync(Write request, CancellationToken ct) => request.Result;

        /// <summary>向查询管线交付指定任务，保留指定的取消信号。</summary>
        public Task<object> HandleAsync(Read request, CancellationToken ct) => request.Result;
    }
}
