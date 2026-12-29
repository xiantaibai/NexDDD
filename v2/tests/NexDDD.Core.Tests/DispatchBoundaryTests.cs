using Microsoft.Extensions.DependencyInjection;
using NexDDD.Authorization;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Core.Tests;

/// <summary>通过真实分发管线和记录调用的测试协作者核对授权、回执与工作单元的调用顺序。</summary>
public sealed class DispatchBoundaryTests
{
    /// <summary>先成功重放一次，再对同一业务键撤销授权，后一次请求不得再访问存储或回执。</summary>
    /// <returns>确认已预热的执行计划仍逐次检查访问权，重复调用不会再次处理业务。</returns>
    [Fact]
    public async Task CachedPlanChecksPermissionBeforeReadingCompletedReceipt()
    {
        var services = new ServiceCollection();
        var receipt = new Receipt();
        services.AddSingleton<IIdempotencyStore>(receipt);
        services.AddSingleton<ICompletedResult<Child, int>>(receipt);
        services.AddScoped<IPermissionPolicy<Child>, Access>();
        services.AddNexDDD().AddHandler<Handler>().AddIdempotencyPolicy<Child, Receipt>();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(73, await dispatcher.SendAsync(new Child(true)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.SendAsync(new Child(false)));
        Assert.Equal(["检查占位", "读取回执"], receipt.Calls);
    }

    /// <summary>只有外层创建和结束工作单元，内层在进入事务行为前被拒绝也须否决提交。</summary>
    /// <returns>检查两条路径调用次数、释放顺序及原始拒绝原因。</returns>
    [Fact]
    public async Task CaughtInnerPermissionFailureStillVetoesOuterCompletion()
    {
        var services = new ServiceCollection();
        var unit = new UnitRecorder();
        services.AddSingleton<IUnitOfWorkManager>(unit);
        services.AddScoped<IPermissionPolicy<Child>, Access>();
        services.AddNexDDD().AddHandler<Handler>().AddCommandBehavior(typeof(UnitOfWorkBehavior<,>));
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal(42, await dispatcher.SendAsync(new Parent(true)));
        Assert.Equal(["开始", "提交", "释放"], unit.Calls);
        unit.Calls.Clear();
        var failure = await Assert.ThrowsAsync<RollbackOnlyException>(() => dispatcher.SendAsync(new Parent(false)));
        Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
        Assert.Equal(["开始", "否决", "拒绝提交", "释放"], unit.Calls);
        Assert.Null(unit.Current);
    }

    /// <summary>内层行为和分发器捕获同一异常时，只向工作单元报告一次并保留首次原因。</summary>
    /// <returns>等待业务异常传播和外层工作单元释放。</returns>
    [Fact]
    public async Task OneVetoPreservesTheFirstFailure()
    {
        var services = new ServiceCollection();
        var unit = new UnitRecorder();
        services.AddSingleton<IUnitOfWorkManager>(unit);
        services.AddNexDDD().AddHandler<Handler>().AddCommandBehavior(typeof(UnitOfWorkBehavior<,>))
            .AddCommandBehavior(typeof(FailChild));
        using var host = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<RollbackOnlyException>(() =>
            host.GetRequiredService<IDispatcher>().SendAsync(new Parent(true)));
        Assert.Equal("内层拒绝", error.InnerException?.Message);
        Assert.Equal(["开始", "否决", "拒绝提交", "释放"], unit.Calls);
    }

    /// <summary>仅在内层命令进入工作单元之后拒绝写入。</summary>
    private sealed class FailChild : ICommandBehavior<Child, int>
    {
        /// <summary>模拟在业务行为处失败，确保外层捕获后仍不能提交。</summary>
        public Task<int> InvokeAsync(Child request, Func<CancellationToken, Task<int>> next, CancellationToken ct) =>
            throw new UnauthorizedAccessException("内层拒绝");
    }

    /// <summary>调度一次内层命令并捕获拒绝，用于检查外层完成时的否决状态。</summary>
    /// <param name="Allowed">本次内层操作的测试权限。</param>
    private sealed record Parent(bool Allowed) : ICommand<int>;

    /// <summary>具有固定业务键的命令，每次调用的授权结果可以不同。</summary>
    /// <param name="Allowed">本次资源访问是否获准。</param>
    private sealed record Child(bool Allowed) : ICommand<int>;

    /// <summary>按本次测试输入决定内层请求的访问权。</summary>
    private sealed class Access : IPermissionPolicy<Child>
    {
        /// <summary>让同一容器中两次请求得到不同的判定。</summary>
        /// <param name="request">包含测试判定的请求。</param>
        /// <param name="ct">调用方的取消信号。</param>
        /// <returns>未取消且测试判定允许时为真。</returns>
        public ValueTask<bool> AllowsAsync(Child request, CancellationToken ct) =>
            ValueTask.FromResult(!ct.IsCancellationRequested && request.Allowed);
    }

    /// <summary>模拟外层业务捕获内层拒绝的调用模式。</summary>
    /// <param name="dispatcher">当前作用域共用的分发器。</param>
    private sealed class Handler(IDispatcher dispatcher) : ICommandHandler<Parent, int>, ICommandHandler<Child, int>
    {
        /// <summary>捕获授权异常并正常返回，让外层工作单元独立判断能否完成。</summary>
        /// <param name="request">控制内层授权的输入。</param>
        /// <param name="ct">传给嵌套调用的取消信号。</param>
        /// <returns>内层返回值，拒绝时返回负数。</returns>
        public async Task<int> HandleAsync(Parent request, CancellationToken ct)
        {
            try { return await dispatcher.SendAsync(new Child(request.Allowed), ct); }
            catch (UnauthorizedAccessException) { return -1; }
        }

        /// <summary>返回与历史回执不同的业务值，便于识别误执行。</summary>
        /// <param name="request">已通过权限检查的子请求。</param>
        /// <param name="ct">返回前检查的取消信号。</param>
        /// <returns>固定的新业务值。</returns>
        public Task<int> HandleAsync(Child request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(42);
        }
    }

    /// <summary>只支持已完成占位的测试存储，记录查重和读取次序，拒绝任何修改。</summary>
    private sealed class Receipt : IIdempotencyPolicy<Child>, IIdempotencyStore, ICompletedResult<Child, int>
    {
        /// <summary>已发生的存储访问，按调用顺序排列。</summary>
        public List<string> Calls { get; } = [];

        /// <summary>本测试只读取已完成回执，不参与事务提交。</summary>
        public bool Transactional => false;

        /// <summary>让不同授权输入指向同一历史回执。</summary>
        /// <param name="command">本次内层命令。</param>
        /// <returns>固定业务键的幂等策略。</returns>
        public IdempotencyRule Describe(Child command) => new("检查", "同一笔业务");

        /// <summary>记录存储访问并提供已经完成的占位状态。</summary>
        /// <param name="claim">由框架依据策略创建的执行记录。</param>
        /// <param name="allowTakeover">此用例不允许接管。</param>
        /// <param name="ct">访问前检查的取消信号。</param>
        /// <returns>已完成状态，分发器应转入读取回执步骤。</returns>
        public Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.False(allowTakeover);
            Calls.Add("检查占位");
            return Task.FromResult(ClaimStatus.Completed);
        }

        /// <summary>记录一次回执读取，未授权请求绝不能进入此方法。</summary>
        /// <param name="command">需要重放的命令。</param>
        /// <param name="ct">读取前检查的取消信号。</param>
        /// <returns>与业务处理器返回值不同的历史值。</returns>
        public Task<int> ReadAsync(Child command, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add("读取回执");
            return Task.FromResult(73);
        }

        /// <summary>只读重放无需核实提交未知，误入时立即失败。</summary>
        /// <param name="key">业务占位键。</param>
        /// <param name="ct">核实请求的取消信号。</param>
        /// <returns>本测试不提供核实结果。</returns>
        public Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>禁止重复完成历史记录，调用即表示管线出错。</summary>
        /// <param name="claim">待完成的记录。</param>
        /// <param name="until">期望保留到的时间。</param>
        /// <param name="ct">完成请求的取消信号。</param>
        /// <returns>始终抛出异常。</returns>
        public Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct) =>
            throw new NotSupportedException();

        /// <summary>禁止释放已完成的占位，调用即表示管线出错。</summary>
        /// <param name="claim">待释放的记录。</param>
        /// <param name="ct">释放请求的取消信号。</param>
        /// <returns>始终抛出异常。</returns>
        public Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>记录工作单元的生命周期调用，用于核对管线所有权，不连接或模拟数据库。</summary>
    private sealed class UnitRecorder : IUnitOfWorkManager, IUnitOfWork
    {
        private Exception? _cause;

        /// <summary>按顺序收集创建、否决、完成和释放请求。</summary>
        public List<string> Calls { get; } = [];

        /// <summary>外层创建后向嵌套命令提供同一个工作单元。</summary>
        public IUnitOfWorkContext? Current { get; private set; }

        /// <summary>收到内层否决后只允许回滚。</summary>
        public bool IsRollbackOnly { get; private set; }

        /// <summary>仅当没有活动单元时才接受新的一轮调用。</summary>
        /// <param name="ct">开始前检查的取消信号。</param>
        /// <returns>本次由外层持有的记录器。</returns>
        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Null(Current);
            Current = this;
            IsRollbackOnly = false;
            _cause = null;
            Calls.Add("开始");
            return ValueTask.FromResult<IUnitOfWork>(this);
        }

        /// <summary>记录内层失败及禁止提交的原因。</summary>
        /// <param name="cause">触发否决的异常。</param>
        public void MarkRollbackOnly(Exception? cause = null)
        {
            IsRollbackOnly = true;
            _cause = cause;
            Calls.Add("否决");
        }

        /// <summary>记录外层完成意图，已被否决时保留原始异常。</summary>
        /// <param name="ct">完成前检查的取消信号。</param>
        /// <returns>未否决时结束调用，否则报告只能回滚。</returns>
        public Task CompleteAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add(IsRollbackOnly ? "拒绝提交" : "提交");
            if (IsRollbackOnly) throw new RollbackOnlyException(_cause);
            return Task.CompletedTask;
        }

        /// <summary>清除当前单元并记录释放，重复释放会被次数断言捕获。</summary>
        /// <returns>同步完成的释放任务。</returns>
        public ValueTask DisposeAsync()
        {
            Current = null;
            Calls.Add("释放");
            return ValueTask.CompletedTask;
        }

        /// <summary>本用例没有事务回调，拒绝意外注册。</summary>
        /// <param name="callback">框架要注册的结束回调。</param>
        public void OnFinished(Func<TransactionOutcome, ValueTask> callback) => throw new NotSupportedException();

        /// <summary>本用例不执行手动保存，误入时立即失败。</summary>
        /// <param name="ct">调用方的取消信号。</param>
        /// <returns>始终抛出异常。</returns>
        public Task SaveChangesAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
