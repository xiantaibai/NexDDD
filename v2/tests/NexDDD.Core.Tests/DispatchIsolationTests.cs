using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Auditing;
using NexDDD.Authorization;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Core.Tests;

/// <summary>从公开分发入口检验管线元数据复用时的容器隔离、服务释放和可观测性。</summary>
public sealed class DispatchIsolationTests
{
    /// <summary>只读请求不需要构造事件队列；命令必须使用当前作用域显式提供的实例，不能漏掉预先加入的事件。</summary>
    /// <returns>验证延迟解析和多次命令期间的队列身份。</returns>
    [Fact]
    public async Task QueriesDoNotResolveTheWriteQueueAndCommandsUseTheRegisteredQueue()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        var created = 0;
        var observed = new List<int>();
        var value = new AsyncLocal<int> { Value = 8 };
        services.AddScoped(_ =>
        {
            created++;
            var queue = new DomainEventQueue();
            queue.Enqueue(new Snapshot(value, observed));
            return queue;
        });
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(2, await dispatcher.QueryAsync(new Request(2)));
        Assert.Equal(0, created);
        await dispatcher.SendAsync(new Request(3));
        await dispatcher.SendAsync(new Request(4));
        Assert.Equal(1, created);
        Assert.Equal([8], observed);
    }

    /// <summary>明确注册的策略集合可能逐次变化。第一次为空时，后续写入仍须重新解析并等待授权。</summary>
    /// <returns>检查后续拒绝不能进入处理器，并验证下一次正常调用没有沿用拒绝结果。</returns>
    [Fact]
    public async Task EmptyPolicyCollectionDoesNotBypassLaterChecks()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        var reads = 0;
        services.AddTransient<IEnumerable<IPermissionPolicy<Request>>>(_ =>
            ++reads == 1 ? Array.Empty<IPermissionPolicy<Request>>() : [new Positive()]);
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(1, await dispatcher.SendAsync(new Request(1)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.SendAsync(new Request(-1)));
        Assert.Equal(2, await dispatcher.SendAsync(new Request(2)));
        Assert.Equal(3, reads);
        Assert.Equal(2, ((Handler)scope.ServiceProvider.GetRequiredService<ICommandHandler<Request, int>>()).Calls);
    }

    /// <summary>在同一注册集合上建立两个容器，后加入的订阅者只在新容器中生效，且随自身作用域释放。</summary>
    /// <returns>核对订阅元数据和处理器实例都不会跨容器或作用域串用。</returns>
    [Fact]
    public async Task SubscriptionPlansResolveOnlyTheCurrentScopesHandlers()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD();
        using var empty = services.BuildServiceProvider(true);
        builder.AddHandler<Handler>();
        using var populated = services.BuildServiceProvider(true);
        var results = new List<int>();
        var snapshot = new Snapshot(new AsyncLocal<int> { Value = 9 }, results);
        using var emptyScope = empty.CreateScope();
        var noSubscribers = emptyScope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();
        await noSubscribers.DispatchAsync(snapshot);
        for (var index = 0; index < 2; index++)
        {
            Handler handler;
            using (var scope = populated.CreateScope())
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();
                await dispatcher.DispatchAsync(snapshot);
                handler = scope.ServiceProvider.GetRequiredService<Handler>();
                Assert.False(handler.Disposed);
            }
            Assert.True(handler.Disposed);
        }
        await noSubscribers.DispatchAsync(snapshot);
        Assert.Equal([9, 9], results);
    }

    /// <summary>两个容器对同一请求启用不同管线，并行作用域中的处理器必须各自释放。</summary>
    /// <returns>全部作用域结束后完成，错误复用服务或读写管线会触发断言。</returns>
    [Fact]
    public async Task PlansStayWithinTheirContainerAndResolveFreshScopedServices()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddHandler<Handler>();
        using var first = services.BuildServiceProvider(true);
        builder.AddCommandBehavior(typeof(Increment));
        using var second = services.BuildServiceProvider(true);

        // 同一注册集合先后构建两个容器，交错执行首次解析和后续调用。
        var handlers = await Task.WhenAll(Enumerable.Range(1, 32).Select(async index =>
        {
            await Task.Yield();
            var modified = index % 2 != 0;
            using var scope = (modified ? second : first).CreateScope();
            var sp = scope.ServiceProvider;
            var handler = (Handler)sp.GetRequiredService<ICommandHandler<Request, int>>();
            var dispatcher = sp.GetRequiredService<IDispatcher>();
            Assert.Equal(index + (modified ? 1 : 0), await dispatcher.SendAsync(new Request(index)));
            Assert.Equal(index, await dispatcher.QueryAsync(new Request(index)));
            Assert.Equal(1, handler.Calls);
            Assert.False(handler.Disposed);
            return handler;
        }));
        Assert.Equal(32, handlers.Distinct().Count());
        Assert.All(handlers, handler => Assert.True(handler.Disposed));
    }

    /// <summary>同一作用域交替拒绝、取消和放行请求，权限决定及异常不能保存在执行计划中。</summary>
    /// <returns>异步授权完成且最后一次请求成功时结束。</returns>
    [Fact]
    public async Task AuthorizationIsEvaluatedForEachCallIncludingAsyncFailures()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        services.AddScoped<IPermissionPolicy<Request>, Positive>();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(1, await dispatcher.SendAsync(new Request(1)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.SendAsync(new Request(-1)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.SendAsync(new Request(2), new CancellationToken(true)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.QueryAsync(new Request(-2)));
        Assert.Equal(3, await dispatcher.SendAsync(new Request(3)));
        Assert.Equal(2, ((Handler)scope.ServiceProvider.GetRequiredService<ICommandHandler<Request, int>>()).Calls);
        Assert.Equal(0, ((Handler)scope.ServiceProvider.GetRequiredService<IQueryHandler<Request, int>>()).Calls);
    }

    /// <summary>用真实活动监听器和作用域审计接收器逐次核对成功、拒绝和提交未知，确保身份随入口变化。</summary>
    /// <returns>所有异步回调完成后核对结果、追踪与审计快照。</returns>
    [Fact]
    public async Task AuditAndTracingRetainPerOperationState()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>().AddMultiTenancy<Grant>((_, _) => null);
        var audit = new Journal();
        services.AddSingleton<IOperationAuditStore>(audit);
        services.AddSingleton<ILogger<OperationAudit>>(audit);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NexDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("study") is Journal current)
                    current.Results.Add((string)activity.GetTagItem("nexddd.result")!);
            },
            ActivityStarted = activity =>
            {
                if (activity.Parent?.GetCustomProperty("study") == audit) activity.SetTag("study", audit);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("测试入口").Start();
        parent.SetCustomProperty("study", audit);
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var tenants = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var actors = scope.ServiceProvider.GetRequiredService<IActorScope>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        using (actors.Enter(new Actor(ActorKind.User, "A"), "first"))
        using (tenants.Change(TenantScope.For(1)))
            Assert.Equal(1, await dispatcher.SendAsync(new Request(1)));
        using (actors.Enter(new Actor(ActorKind.User, "B"), "second"))
        using (tenants.Change(TenantScope.For(2)))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.SendAsync(new Request(-1)));
            await Assert.ThrowsAsync<CommitOutcomeUnknownException>(() => dispatcher.SendAsync(new Request(0)));
        }
        Assert.Equal(["success", "error", "unknown"], audit.Results);
        Assert.Equal(["first", "second", "second"], audit.Entries.Select(x => x.TraceId));
        Assert.Equal(["A", "B", "B"], audit.Entries.Select(x => x.Actor.Id));
        Assert.Equal([OperationOutcome.Returned, OperationOutcome.Failed, OperationOutcome.Unknown],
            audit.Entries.Select(x => x.Outcome));
        Assert.Equal([1L, 2L, 2L], audit.Entries.Select(x => x.Tenant.Id!.Value));
        Assert.All(audit.Entries, entry => Assert.True(entry.Duration >= TimeSpan.Zero));
        Assert.Equal(3, audit.Logged);
    }

    /// <summary>只向两个测试用户授予各自租户的访问权。</summary>
    private sealed class Grant : ITenantAccess
    {
        /// <summary>以固定的测试映射检查目标租户，拒绝其余组合。</summary>
        /// <param name="actor">当前入口身份。</param>
        /// <param name="target">要进入的目标租户。</param>
        /// <returns>身份与租户编号是否匹配。</returns>
        public bool CanEnter(Actor actor, TenantScope target) => (actor.Id, target.Id) is ("A", 1) or ("B", 2);
    }

    /// <summary>在已使用过的分发器上动态挂接和释放指标监听，不借助活动监听器触发度量。</summary>
    /// <returns>完成三次查询并确认仅监听期间产生计数和耗时。</returns>
    [Fact]
    public async Task MetricsCanBeEnabledAfterResolvingAPlan()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var request = new Request(1);
        Assert.Equal(1, await dispatcher.QueryAsync(request));
        var measuring = new AsyncLocal<bool> { Value = true };
        var count = 0L;
        var durations = new List<double>();
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == NexDiagnostics.Name) owner.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (measuring.Value && instrument.Name == "nexddd.operations") count += value;
            });
            listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (measuring.Value && instrument.Name == "nexddd.duration") durations.Add(value);
            });
            listener.Start();
            Assert.Equal(1, await dispatcher.QueryAsync(request));
        }
        Assert.Equal(1, await dispatcher.QueryAsync(request));
        Assert.Equal(1, count);
        Assert.True(Assert.Single(durations) >= 0);
    }

    /// <summary>空队列也要检查处理器返回前发生的取消，显式注册的审计集合应收到取消结果。</summary>
    /// <returns>验证下一次分发不受上次取消影响。</returns>
    [Fact]
    public async Task EmptyQueueStillObservesLateCancellationAndExplicitAuditCollection()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        var audit = new Journal();
        services.AddSingleton<IEnumerable<IOperationAuditStore>>([audit]);
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.SendAsync(new Request(1, source.Cancel), source.Token));
        Assert.Equal(2, await dispatcher.SendAsync(new Request(2)));
        Assert.Equal([OperationOutcome.Cancelled, OperationOutcome.Returned], audit.Entries.Select(x => x.Outcome));
    }

    /// <summary>同步处理器切换逻辑上下文后，外层事件仍应看到进入管线前的值，另一命令不能误用上一个计划。</summary>
    /// <returns>事件排空且同一结果类型的两种命令交替执行后完成。</returns>
    [Fact]
    public async Task SynchronousContextChangesDoNotReachOuterEvents()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var current = new AsyncLocal<int> { Value = 17 };
        var observed = new List<int>();
        scope.ServiceProvider.GetRequiredService<DomainEventQueue>().Enqueue(new Snapshot(current, observed));
        Assert.Equal(1, await dispatcher.SendAsync(new Request(1, () => current.Value = 99)));
        Assert.Equal([17], observed);
        Assert.Equal(17, current.Value);
        Assert.Equal(42, await dispatcher.SendAsync(new Other()));
        Assert.Equal(3, await dispatcher.SendAsync(new Request(3)));
    }

    /// <summary>携带测试上下文和结果集合，供外层排空事件时读取。</summary>
    /// <param name="Current">测试入口的逻辑上下文。</param>
    /// <param name="Observed">订阅者实际读取的值。</param>
    private sealed record Snapshot(AsyncLocal<int> Current, List<int> Observed) : IDomainEvent;

    /// <summary>与主命令具有相同的返回值类型，使用另一份处理器登记。</summary>
    private sealed record Other : ICommand<int>;

    /// <summary>让同一请求类型同时使用命令和查询入口，验证两套元数据不会相互污染。</summary>
    /// <param name="Value">正数原样返回，零和负数模拟不同失败。</param>
    /// <param name="OnReturn">模拟处理器同步返回前的取消或上下文切换。</param>
    private sealed record Request(int Value, Action? OnReturn = null) : ICommand<int>, IQuery<int>;

    /// <summary>记录当前作用域使用次数，释放后拒绝再次处理请求。</summary>
    private sealed class Handler : ICommandHandler<Request, int>, IQueryHandler<Request, int>,
        ICommandHandler<Other, int>, IDomainEventHandler<Snapshot>, IDisposable
    {
        /// <summary>当前处理器的调用次数。</summary>
        public int Calls { get; private set; }
        /// <summary>所属作用域是否已释放此实例。</summary>
        public bool Disposed { get; private set; }

        /// <summary>同步返回正数，负数拒绝，零通过失败任务模拟提交结果未知。</summary>
        /// <param name="request">决定分支的测试输入。</param>
        /// <param name="ct">执行前检查的取消信号。</param>
        /// <returns>本次结果或异步传播的失败。</returns>
        public Task<int> HandleAsync(Request request, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            ct.ThrowIfCancellationRequested();
            Calls++;
            request.OnReturn?.Invoke();
            return request.Value switch
            {
                < 0 => throw new UnauthorizedAccessException(),
                0 => Task.FromException<int>(new CommitOutcomeUnknownException(new IOException())),
                _ => Task.FromResult(request.Value)
            };
        }

        /// <summary>为第二种命令返回固定数值，便于检查计划选择。</summary>
        /// <param name="request">无需参数的另一命令。</param>
        /// <param name="ct">返回前检查的取消信号。</param>
        /// <returns>固定的业务结果。</returns>
        public Task<int> HandleAsync(Other request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(42);
        }

        /// <summary>在外层事件处理开始时记录当前上下文。</summary>
        /// <param name="item">包含测试入口和记录集合的事件。</param>
        /// <param name="ct">追加结果前检查的取消信号。</param>
        /// <returns>同步记录完成的任务。</returns>
        public Task HandleAsync(Snapshot item, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            ct.ThrowIfCancellationRequested();
            item.Observed.Add(item.Current.Value);
            return Task.CompletedTask;
        }

        /// <summary>记录容器已释放处理器，用于发现跨作用域的错误缓存。</summary>
        public void Dispose() => Disposed = true;
    }

    /// <summary>只修改第二个容器的命令结果，便于识别读写或容器串用。</summary>
    private sealed class Increment : ICommandBehavior<Request, int>
    {
        /// <summary>等待后续步骤成功再调整结果，保留异常和取消。</summary>
        /// <param name="request">当前命令。</param>
        /// <param name="next">后续管线。</param>
        /// <param name="ct">传向后续步骤的取消信号。</param>
        /// <returns>业务值加一。</returns>
        public async Task<int> InvokeAsync(Request request, Func<CancellationToken, Task<int>> next, CancellationToken ct)
        {
            await Task.Yield();
            return await next(ct) + 1;
        }
    }

    /// <summary>按请求值异步执行资源授权，拒绝负数。</summary>
    private sealed class Positive : IPermissionPolicy<Request>
    {
        /// <summary>异步切换后再检查取消与请求值。</summary>
        /// <param name="request">本次授权的目标。</param>
        /// <param name="ct">若已取消则抛出取消异常。</param>
        /// <returns>正数才被授权。</returns>
        public async ValueTask<bool> AllowsAsync(Request request, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return request.Value > 0;
        }
    }

    /// <summary>在独立测试容器中收集普通审计条目和日志，供追踪结果交叉核对。</summary>
    private sealed class Journal : IOperationAuditStore, ILogger<OperationAudit>
    {
        /// <summary>按记录顺序保存的快照。</summary>
        public List<OperationAudit> Entries { get; } = [];
        /// <summary>本次测试入口下的操作追踪标签。</summary>
        public List<string> Results { get; } = [];
        /// <summary>信息级操作日志的数量。</summary>
        public int Logged { get; private set; }

        /// <summary>异步追加审计快照，检验调用方等待写入完成。</summary>
        /// <param name="entry">本次操作的快照。</param>
        /// <param name="ct">审计独立于业务请求取消。</param>
        /// <returns>快照追加完成的任务。</returns>
        public async Task RecordAsync(OperationAudit entry, CancellationToken ct)
        {
            await Task.Yield();
            Entries.Add(entry);
        }

        /// <summary>测试日志只需要信息级别。</summary>
        /// <param name="level">待检查的日志级别。</param>
        /// <returns>信息级别时为真。</returns>
        public bool IsEnabled(LogLevel level) => level == LogLevel.Information;

        /// <summary>本接收器不创建额外作用域。</summary>
        /// <typeparam name="TState">调用方状态的类型。</typeparam>
        /// <param name="state">传入的状态。</param>
        /// <returns>空值表示没有待释放的资源。</returns>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <summary>只统计启用的日志条数，不保存请求内容。</summary>
        /// <typeparam name="TState">日志状态类型。</typeparam>
        /// <param name="level">记录级别。</param>
        /// <param name="eventId">事件编号。</param>
        /// <param name="state">结构化状态。</param>
        /// <param name="exception">可选异常。</param>
        /// <param name="formatter">可选用的格式化逻辑。</param>
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Logged++;
        }
    }
}
