using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Locking;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Idempotency;
using NexDDD.Validation;

namespace NexDDD.Core.Tests;

/// <summary>从业务入口观察配置错误，验证提示可用于修复且不暴露内部执行计划。</summary>
public sealed class RegistrationDiagnosticTests
{
    /// <summary>校验高级扩展仍可公开使用，业务侧的常见入口保持默认可见。</summary>
    [Fact]
    public void OnlyInfrastructureContractsAreMarkedAdvanced()
    {
        var advanced = typeof(IDispatcher).Assembly.GetExportedTypes()
            .Where(type => Attribute.GetCustomAttribute(type, typeof(System.ComponentModel.EditorBrowsableAttribute))
                is System.ComponentModel.EditorBrowsableAttribute { State: System.ComponentModel.EditorBrowsableState.Advanced })
            .Select(type => type.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["ConsumerRoute", "ExecutionRecord", "IExtendedReadAccess", "IFinalRegistration",
            "INestedCommandSave", "IOperationScope", "IRestrictedReader`1", "IUnitOfWorkParticipant"], advanced);
    }

    /// <summary>未登记的命令和查询应指向业务契约，保留可等待的异常。</summary>
    /// <returns>核对两个入口错误信息的任务。</returns>
    [Fact]
    public async Task MissingRequestsIdentifyTheBusinessType()
    {
        var services = new ServiceCollection();
        services.AddNexDDD();
        await using var host = services.BuildServiceProvider();
        var bus = host.GetRequiredService<IDispatcher>();
        foreach (var failure in new[]
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.QueryAsync(new Lookup())),
            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new Save()))
        })
        {
            Assert.Contains("NEX1001", failure.Message);
            Assert.Equal("NEX1001", failure.Data["NexDDD.Code"]);
            Assert.DoesNotContain("RequestPlan", failure.Message);
            Assert.Contains("AddHandlersFrom", failure.Message);
            Assert.Contains("AddNexDDD<TMarker>()", failure.Message);
            Assert.Contains("AddNexDDDWeb<TMarker>()", failure.Message);
        }
    }

    /// <summary>启动校验能识别处理器缺少的直接依赖，给出注册建议且不会创建依赖实例。</summary>
    [Fact]
    public void ValidateDependencyByTypeWithoutResolvingIt()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddHandler<Reader>();
        var duplicate = Assert.Throws<InvalidOperationException>(() => builder.AddHandler<Reader>());
        Assert.Contains("NEX1002", duplicate.Message);
        Assert.Contains(nameof(Reader), duplicate.Message);
        using var host = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD);
        Assert.Contains("NEX1003", error.Message);
        Assert.Contains(nameof(Reader), error.Message);
        Assert.Contains(nameof(IIndex), error.Message);
        Assert.Contains("AddScoped", error.Message);
        services.AddScoped<IIndex>(_ => throw new InvalidOperationException("禁止在启动时创建业务实例。"));
        using var configured = services.BuildServiceProvider();
        configured.ValidateNexDDD();
    }

    /// <summary>指定命名能力时，漏注册必须报告具体契约和名称。</summary>
    [Fact]
    public void NamedProviderErrorsIdentifyTheRegistration()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().RequireProvider<IIndex>("billing");
        using var host = services.BuildServiceProvider();
        var failure = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD);
        Assert.Contains("NEX1101", failure.Message);
        Assert.Contains("billing", failure.Message);
        Assert.Contains("AddProvider", failure.Message);
    }

    /// <summary>不依赖工作单元时，先启用命令锁、再加幂等与输入验证，仍应先拒绝无效输入。</summary>
    /// <returns>检查输入错误发生在任何外部锁访问前的任务。</returns>
    [Fact]
    public async Task BuiltInsFollowSemanticOrderEvenWithoutTransactions()
    {
        var services = new ServiceCollection();
        services.AddScoped<IDistributedLock>(_ => throw new InvalidOperationException("无效命令不应获取锁。"));
        services.AddNexDDD().AddHandler<Writer>().AddCommandLock<Save, Resource>()
            .AddIdempotency().AddValidation();
        using var host = services.BuildServiceProvider();
        host.ValidateNexDDD();
        var bus = host.GetRequiredService<IDispatcher>();
        await Assert.ThrowsAsync<InputValidationException>(() => bus.SendAsync(new Save()));
    }

    /// <summary>原生接口注册不建立计划，不能在启动时静默接受，更不能吞掉事件。</summary>
    /// <returns>检查绕过启动验证时的事件失败路径。</returns>
    [Fact]
    public async Task BareContractsRequirePlans()
    {
        foreach (var contract in new[] { typeof(ICommandHandler<Save, int>), typeof(IQueryHandler<Lookup, int>), typeof(IDomainEventHandler<Saved>) })
        {
            var services = new ServiceCollection();
            services.AddNexDDD();
            services.AddScoped(contract, _ => throw new InvalidOperationException("不能在启动时调用工厂。"));
            using var host = services.BuildServiceProvider();
            var message = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD).Message;
            Assert.Contains("NEX1005", message);
            Assert.Contains(contract.Name, message);
            Assert.Contains("AddHandler", message);
            if (contract == typeof(IDomainEventHandler<Saved>))
                Assert.Contains("NEX1005", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    host.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(new Saved()))).Message);
        }
    }

    /// <summary>提供程序能力只能由当前容器提供，后续补充的注册不会污染旧容器。</summary>
    [Fact]
    public void HostUsesOwnProviders()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddCommandLock<Save, Resource>();
        using var before = services.BuildServiceProvider();
        services.AddKeyedScoped<IDistributedLock>("custom", (_, _) => throw new InvalidOperationException("禁止在启动时获取命名锁。"));
        using var named = services.BuildServiceProvider();
        named.ValidateNexDDD();
        services.AddScoped<IDistributedLock>(_ => throw new InvalidOperationException("禁止在启动时获取锁。"));
        services.AddKeyedScoped<ICommandHandler<Save, int>, Writer>("custom");
        using var after = services.BuildServiceProvider();
        after.ValidateNexDDD();
        Assert.Contains("NEX1101", Assert.Throws<InvalidOperationException>(before.ValidateNexDDD).Message);
    }

    /// <summary>开放行为的约束冲突必须可定位，显式封闭后只进入匹配的管线。</summary>
    /// <returns>确认同一作用域的命令、查询和事件共享普通处理器。</returns>
    [Fact]
    public async Task ConstrainedBehaviorIsCheckedBeforeServing()
    {
        var invalid = new ServiceCollection();
        invalid.AddNexDDD().AddHandler<Writer>().AddCommandBehavior(typeof(Restricted<,>));
        using var broken = invalid.BuildServiceProvider();
        var message = Assert.Throws<InvalidOperationException>(broken.ValidateNexDDD).Message;
        Assert.Contains("NEX1006", message);
        Assert.Contains(nameof(Save), message);
        Assert.Contains("Restricted", message);

        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Writer>().AddHandler<Shared>().AddCommandBehavior(typeof(Restricted<Tagged, int>));
        using var host = services.BuildServiceProvider();
        host.ValidateNexDDD();
        var bus = host.GetRequiredService<IDispatcher>();
        Assert.Equal(1, await bus.SendAsync(new Save("a")));
        Assert.Equal(11, await bus.SendAsync(new Tagged()));
        Assert.Same(host.GetRequiredService<ICommandHandler<Tagged, int>>(), host.GetRequiredService<IQueryHandler<Tagged, int>>());
        Assert.Same(host.GetRequiredService<Shared>(), host.GetRequiredService<IDomainEventHandler<Changed>>());
    }

    /// <summary>在框架注册之后增加接口装饰时，分发器应走宿主选定的入口，不能直接绕开。</summary>
    /// <returns>检查变更只影响被装饰的契约，读写计划不会相互串用。</returns>
    [Fact]
    public async Task ExplicitOverrideTakesPrecedenceOverSharedAlias()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Shared>();
        services.AddScoped<IQueryHandler<Tagged, int>>(_ => new Shared(9));
        using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        using var scope = host.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(9, await bus.QueryAsync(new Tagged()));
        Assert.Equal(1, await bus.SendAsync(new Tagged()));
    }

    /// <summary>同一事件已有订阅时，手工追加的无计划订阅者也必须能被定位。</summary>
    [Fact]
    public void MixedEventRegistrationsCannotHideAnUnplannedSubscriber()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Subscription>();
        services.AddScoped<IDomainEventHandler<Saved>>(_ => throw new InvalidOperationException("不能构造订阅者。"));
        using var host = services.BuildServiceProvider(true);
        var failure = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD);
        Assert.Equal("NEX1005", failure.Data["NexDDD.Code"]);
        Assert.Contains(nameof(Saved), failure.Message);
    }

    /// <summary>暴露事件接口和具体类型时，订阅者也只创建和释放一次。</summary>
    /// <returns>验证事件接口与分发器对同一资源的调用次数。</returns>
    [Fact]
    public async Task EventOwnershipIsUnique()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Subscription>();
        await using var host = services.BuildServiceProvider(true);
        Subscription subscriber;
        await using (var scope = host.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            subscriber = sp.GetRequiredService<Subscription>();
            await sp.GetRequiredService<IDomainEventHandler<Saved>>().HandleAsync(new Saved(), default);
            await sp.GetRequiredService<IDomainEventDispatcher>().DispatchAsync(new Saved());
            Assert.Equal(2, subscriber.Calls);
        }
        Assert.Equal(1, subscriber.Disposals);
    }

    /// <summary>由可释放订阅者观察的保存事实。</summary>
    private sealed record Saved : IDomainEvent;
    /// <summary>由多契约处理器观察的变更事实。</summary>
    private sealed record Changed : IDomainEvent;
    /// <summary>限定只允许指定命令参加的业务管线。</summary>
    private interface ITag;
    /// <summary>同时参与读写的受限请求。</summary>
    private sealed record Tagged : ICommand<int>, IQuery<int>, ITag;

    /// <summary>通过返回数值区分限定行为是否生效。</summary>
    private sealed class Restricted<T, R> : ICommandBehavior<T, R> where T : ICommand<R>, ITag
    {
        /// <summary>等待处理器并在结果上增加可识别的偏移量。</summary>
        public async Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct) =>
            (R)(object)(10 + (int)(object)(await next(ct))!);
    }

    /// <summary>用于检查读写接口和事件是否共用相同作用域对象。</summary>
    /// <param name="value">用于区分宿主重新登记的处理器和原始实现的返回值。</param>
    private sealed class Shared(int value = 1) : ICommandHandler<Tagged, int>, IQueryHandler<Tagged, int>, IDomainEventHandler<Changed>
    {
        /// <summary>返回受限行为处理前的起始值。</summary>
        public Task<int> HandleAsync(Tagged request, CancellationToken ct) => Task.FromResult(value);
        /// <summary>确认事件调用保留原始取消信号。</summary>
        public Task HandleAsync(Changed item, CancellationToken ct) => Task.Delay(0, ct);
    }

    /// <summary>记录事件调用与异步资源释放次数。</summary>
    private sealed class Subscription : IDomainEventHandler<Saved>, IAsyncDisposable
    {
        /// <summary>业务处理总次数。</summary>
        public int Calls { get; private set; }
        /// <summary>容器释放总次数。</summary>
        public int Disposals { get; private set; }
        /// <summary>将不同接口收到的事件记入当前实例。</summary>
        public Task HandleAsync(Saved item, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
        /// <summary>记录容器的每次异步释放，以便发现重复所有权。</summary>
        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>核对手动登记和未订阅诊断，诊断不读取或消费事件内容。</summary>
    /// <returns>等待队列完成分发并清理跟踪信息。</returns>
    [Fact]
    public async Task UnhandledDiagnosticsRespectTrackingAndOptIn()
    {
        var traces = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == NexDDD.Diagnostics.NexDiagnostics.Name,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "domain.event.unhandled" &&
                    activity.GetTagItem("nexddd.event") as string == typeof(Orphan).FullName)
                    traces.Enqueue(activity.OperationName);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        foreach (var enabled in new[] { false, true })
        {
            var services = new ServiceCollection();
            services.AddNexDDD().ConfigureDomainEventCommands(options => options.TraceHandlers = enabled);
            using var host = services.BuildServiceProvider();
            var queue = host.GetRequiredService<DomainEventQueue>();
            var source = new Source();
            Assert.False(queue.IsTracked(source));
            queue.Track(source);
            Assert.True(queue.IsTracked(source));
            Assert.False(queue.IsTracked(new Source()));
            Assert.Single(source.PendingEvents);
            await queue.DrainAsync(host.GetRequiredService<IDomainEventDispatcher>());
            Assert.False(queue.IsTracked(source));
            Assert.Empty(source.PendingEvents);
            Assert.Equal(enabled ? 1 : 0, traces.Count);
        }
    }

    /// <summary>刻意没有订阅者的本地事件。</summary>
    private sealed record Orphan : IDomainEvent;

    /// <summary>使用相同业务标识的不同聚合，核对事件队列按引用判断来源。</summary>
    private sealed class Source : AggregateRoot
    {
        /// <summary>创建一个携带单条事件的来源。</summary>
        public Source() : base(1) => Raise(new Orphan());
    }

    /// <summary>要求索引服务的查询输入。</summary>
    private sealed record Lookup : IQuery<int>;

    /// <summary>测试处理器需要的业务查询依赖。</summary>
    private interface IIndex
    {
        /// <summary>可见记录数量。</summary>
        int Count { get; }
    }

    /// <summary>应在启动时发现其依赖缺失的查询处理器。</summary>
    /// <param name="index">调用方应登记的业务索引。</param>
    private sealed class Reader(IIndex index) : IQueryHandler<Lookup, int>
    {
        /// <summary>读取已登记的索引数量。</summary>
        public Task<int> HandleAsync(Lookup query, CancellationToken ct) => Task.FromResult(index.Count);
    }

    /// <summary>默认缺少必填名称，检查前置验证的执行顺序。</summary>
    /// <param name="Name">待保存的业务名称。</param>
    private sealed record Save([property: System.ComponentModel.DataAnnotations.Required] string? Name = null) : ICommand<int>;

    /// <summary>用名称长度代表成功写入的结果。</summary>
    private sealed class Writer : ICommandHandler<Save, int>
    {
        /// <summary>只有通过校验和锁保护的请求才可执行此操作。</summary>
        public Task<int> HandleAsync(Save command, CancellationToken ct) => Task.FromResult(command.Name!.Length);
    }

    /// <summary>为测试写入提供互斥资源标识。</summary>
    private sealed class Resource : ICommandLockPolicy<Save>
    {
        /// <summary>使用固定资源，便于发现顺序错误导致的锁请求。</summary>
        public LockRule Describe(Save request) => new("save", "item", TimeSpan.FromSeconds(1));
    }
}
