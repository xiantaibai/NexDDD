using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.Core.Tests;

/// <summary>核对事件中的命令检测与处理器追踪，各容器的配置必须独立。</summary>
public sealed class EventCommandPolicyTests
{
    /// <summary>所有检测模式下分别开关追踪，记录间接调用及拒绝后的作用域恢复。</summary>
    /// <param name="mode">本轮调用选用的告警或拒绝策略。</param>
    /// <param name="trace">是否为订阅者生成跟踪活动。</param>
    /// <returns>真实处理器、日志和追踪的断言任务。</returns>
    [Theory]
    [InlineData(EventCommandDetection.Off, false)]
    [InlineData(EventCommandDetection.Off, true)]
    [InlineData(EventCommandDetection.Warn, false)]
    [InlineData(EventCommandDetection.Warn, true)]
    [InlineData(EventCommandDetection.Throw, false)]
    [InlineData(EventCommandDetection.Throw, true)]
    public async Task DetectionAndTracingAreIndependent(EventCommandDetection mode, bool trace)
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddSingleton(typeof(ILogger<>), typeof(Capture<>));
        services.AddScoped<Bridge>();
        DomainEventCommandOptions? original = null;
        services.AddNexDDD().AddHandler<Receiver>().ConfigureDomainEventCommands(o =>
        {
            original = o;
            o.Detection = mode;
            o.TraceHandlers = trace;
        });
        original!.Detection = EventCommandDetection.Off;
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == NexDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("nexddd.event") as string == typeof(Notice).FullName)
                    log.Add($"订阅者 {activity.GetTagItem("nexddd.handler")}");
            }
        };
        ActivitySource.AddActivityListener(activityListener);
        var request = new Notice(1);
        if (mode == EventCommandDetection.Throw)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync(request));
            Assert.Contains("NEX_EVENT_COMMAND", error.Message);
            Assert.DoesNotContain("执行", log);
        }
        else
        {
            await dispatcher.DispatchAsync(request);
            Assert.Contains("执行", log);
        }
        Assert.Equal(mode == EventCommandDetection.Warn, log.Any(x => x.Contains("NEX_EVENT_COMMAND") &&
            x.Contains(nameof(Notice)) && x.Contains(nameof(Receiver)) && x.Contains(nameof(Write))));
        Assert.Equal(trace, log.Contains($"订阅者 {typeof(Receiver).FullName}"));
        Assert.DoesNotContain(log, line => line.Contains("载荷不可见"));
        log.Clear();
        await dispatcher.SendAsync(new Write("正常调用"));
        Assert.Single(log, x => x == "执行");
        Assert.DoesNotContain(log, line => line.Contains("NEX_EVENT_COMMAND"));
    }

    /// <summary>无观察者和无可选检测时仍要限制递归及同级扇出，失败后允许下一次独立操作。</summary>
    /// <returns>从统一分发器发起的真实调用任务。</returns>
    [Fact]
    public async Task LimitsSurviveDisabledWarningsAndResetAfterFailure()
    {
        var services = new ServiceCollection();
        services.AddScoped<List<string>>().AddScoped<Bridge>();
        services.AddNexDDD().AddHandler<Receiver>().ConfigureDomainEventCommands(o =>
        {
            o.Detection = EventCommandDetection.Off;
            o.MaxDepth = 2;
            o.MaxCommandsPerRoot = 1;
        });
        using var host = services.BuildServiceProvider();
        var dispatcher = host.GetRequiredService<IDispatcher>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync(new Notice(2)));
        await dispatcher.DispatchAsync(new Notice(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(new Recurse(2)));
        await dispatcher.SendAsync(new Recurse(1));
        Assert.Equal(2, host.GetRequiredService<List<string>>().Count);
    }

    /// <summary>注册阶段拒绝范围、枚举和重复设置错误。</summary>
    [Fact]
    public void InvalidOrDuplicatePoliciesAreRejected()
    {
        var builder = new ServiceCollection().AddNexDDD();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConfigureDomainEventCommands(o => o.MaxDepth = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConfigureDomainEventCommands(o => o.MaxDepth = 65));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConfigureDomainEventCommands(o => o.MaxCommandsPerRoot = 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConfigureDomainEventCommands(o => o.Detection = (EventCommandDetection)42));
        builder.ConfigureDomainEventCommands(_ => { });
        Assert.Throws<InvalidOperationException>(() => builder.ConfigureDomainEventCommands(_ => { }));
    }

    /// <summary>请求订阅者发起指定数量的命令。</summary>
    /// <param name="Count">本轮尝试次数。</param>
    private sealed record Notice(int Count) : IDomainEvent;
    /// <summary>带有禁止输出内容的无返回值写入请求。</summary>
    /// <param name="Content">检查日志脱敏的合成载荷。</param>
    private sealed record Write(string Content) : ICommand;
    /// <summary>在同一作用域中按指定次数递归发送。</summary>
    /// <param name="Remaining">剩余嵌套次数。</param>
    private sealed record Recurse(int Remaining) : ICommand;

    /// <summary>通过额外服务间接发命令，验证无需扫描订阅者的构造参数。</summary>
    /// <param name="dispatcher">当前作用域的命令分发器。</param>
    private sealed class Bridge(ICommandDispatcher dispatcher)
    {
        /// <summary>发起一次带测试载荷的写入。</summary>
        /// <param name="ct">外层的取消信号。</param>
        /// <returns>命令实际返回的任务。</returns>
        public Task Invoke(CancellationToken ct) => dispatcher.SendAsync(new Write("载荷不可见"), ct);
    }

    /// <summary>同时处理诊断事件、被检测的写入及受限的递归命令。</summary>
    /// <param name="bridge">转交间接写入的服务。</param>
    /// <param name="log">测试观察到的调用。</param>
    /// <param name="dispatcher">本次递归使用的入口。</param>
    private sealed class Receiver(Bridge bridge, List<string> log, IDispatcher dispatcher)
        : IDomainEventHandler<Notice>, ICommandHandler<Write>, ICommandHandler<Recurse>
    {
        /// <summary>按输入次数顺序发起间接命令。</summary>
        /// <param name="item">写入次数。</param>
        /// <param name="ct">传入各次写入的取消信号。</param>
        /// <returns>最后一次间接调用完成的任务。</returns>
        public async Task HandleAsync(Notice item, CancellationToken ct)
        {
            for (var i = 0; i < item.Count; i++)
                await bridge.Invoke(ct);
        }

        /// <summary>记录真正进入处理器的写入，不保存请求正文。</summary>
        /// <param name="command">被检测的命令。</param>
        /// <param name="ct">调用方的取消信号。</param>
        /// <returns>同步完成的任务。</returns>
        public Task HandleAsync(Write command, CancellationToken ct)
        {
            log.Add("执行");
            return Task.CompletedTask;
        }

        /// <summary>逐层调度直到抵达指定深度或由策略主动中止。</summary>
        /// <param name="command">剩余层数。</param>
        /// <param name="ct">传给下一层的取消信号。</param>
        /// <returns>嵌套命令链的完成任务。</returns>
        public Task HandleAsync(Recurse command, CancellationToken ct) => command.Remaining == 0
            ? Task.CompletedTask : dispatcher.SendAsync(new Recurse(command.Remaining - 1), ct);
    }

    /// <summary>捕获事件警告，核实路径清晰且不含敏感值。</summary>
    /// <param name="log">本测试独享的日志列表。</param>
    /// <typeparam name="T">宿主正在解析的日志类别。</typeparam>
    private sealed class Capture<T>(List<string> log) : ILogger<T>
    {
        /// <summary>测试日志无需嵌套作用域。</summary>
        /// <typeparam name="TState">当前范围的状态类型。</typeparam>
        /// <param name="state">测试范围上下文。</param>
        /// <returns>不创建资源，因此返回空值。</returns>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        /// <summary>接收所有级别用于检查不应泄露的载荷。</summary>
        /// <param name="level">待记录的级别。</param>
        /// <returns>始终允许记录。</returns>
        public bool IsEnabled(LogLevel level) => true;
        /// <summary>保存日志最终显示文本以供测试断言。</summary>
        /// <typeparam name="TState">日志的结构化状态。</typeparam>
        /// <param name="level">日志级别。</param>
        /// <param name="id">事件编号。</param>
        /// <param name="state">格式化输入。</param>
        /// <param name="error">附带的异常。</param>
        /// <param name="format">框架提供的格式化器。</param>
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format) => log.Add(format(state, error));
    }
}
