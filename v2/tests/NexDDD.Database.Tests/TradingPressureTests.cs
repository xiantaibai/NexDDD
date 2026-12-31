using System.Net;
using System.Linq.Expressions;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Tests.Contracts;

namespace NexDDD.Database.Tests;

/// <summary>验证写入入口在达到容量、取消排队、连续版本冲突和路由变化时的行为。</summary>
public sealed partial class TradingTests
{
    /// <summary>用作用域内可变的权限规则检查单行和批量路径，每次保存都必须重新验证当前主体。</summary>
    private sealed class AccountAccess : IDataRule<Account>
    {
        internal bool Enabled { get; set; }
        internal bool InvalidField { get; set; }
        internal long[] Allowed { get; set; } = [];

        /// <summary>测试允许读取全部账户，确保写入仍受独立规则约束。</summary>
        public Expression<Func<Account, bool>> Read => _ => true;

        /// <summary>覆盖标量、数组成员和未受并发保护字段的检查。非法字段即使在授权时也应拒绝。</summary>
        public Expression<Func<Account, bool>> Write => InvalidField ? row => row.Balance > 0 :
            Allowed.Length == 0 ? row => Enabled && row.Id == 912 : row => Enabled && Allowed.Contains(row.Id);
    }

    /// <summary>核对单行解释执行和批量编译均不保留上一次的授权结果，非法字段仍阻断保存。</summary>
    /// <returns>完成每次授权判断并回滚临时账户，释放当前交易作用域。</returns>
    [DatabaseFact]
    public async Task SingleAndBatchSavesCheckCurrentRuleAndRejectUnprotectedFields()
    {
        var services = new ServiceCollection();
        services.AddTrading(TestDatabase.Configure);
        services.AddScoped<IDataRule<Account>, AccountAccess>();
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var access = Assert.IsType<AccountAccess>(scope.ServiceProvider.GetRequiredService<IDataRule<Account>>());
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var account = new Account(912, 100);
        db.Add(account);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
        access.Enabled = true;
        await db.SaveChangesAsync();
        db.Entry(account).Property(x => x.Balance).IsModified = true;
        access.Enabled = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
        access.Enabled = true;
        access.InvalidField = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        access.InvalidField = false;
        access.Allowed = [912];
        await db.SaveChangesAsync();
        db.AddRange(new Account(913, 100), new Account(914, 100));
        access.Allowed = [913];
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
        access.Allowed = [913, 914];
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.Set<Account>().CountAsync(x => x.Id >= 912 && x.Id <= 914));
        await transaction.RollbackAsync();
    }

    /// <summary>使用真实 EF 事件验证归属、版本和审计共享一次扫描，同时保留 EF 最后一次变更检测。</summary>
    /// <returns>核对数据库中实际落地的版本和创建主体后回滚隔离事务。</returns>
    [DatabaseFact]
    public async Task SaveInterceptorsShareOneSnapshotAndPreserveFinalDetection()
    {
        await using var host = QueuedHost();
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.AddRange(new Account(902, 200), new Account(903, 200));
        int detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;
        await db.SaveChangesAsync();
        Assert.Equal(2, detections);
        var saved = await db.Set<Account>().AsNoTracking().Where(a => a.Id == 902 || a.Id == 903).ToListAsync();
        Assert.Equal(2, saved.Count);
        Assert.All(saved, account =>
        {
            Assert.Equal(1, account.Version);
            Assert.Equal("Anonymous", account.CreatedBy);
        });
        await transaction.RollbackAsync();
    }

    /// <summary>满载后立即拒绝，等待取消后新请求可继续入队。重复释放不应多放行请求。</summary>
    /// <returns>名额回收和路由稳定性均符合约定后完成。</returns>
    [Fact]
    public async Task AdmissionBoundsAndCancellationAreIndependentOfRouting()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentAdmission(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentAdmission(1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PaymentAdmission.Partition(1, 1, 0));
        Assert.Equal(4, Enumerable.Range(0, 32).Select(i => PaymentAdmission.Partition(1, i, 4)).Distinct().Count());
        Assert.Equal(2, PaymentAdmission.Partition(1, 101, 4));
        using var admission = new PaymentAdmission(1, 1);
        using var first = await admission.EnterAsync(default);
        Assert.NotNull(first);
        using var stop = new CancellationTokenSource();
        var waiting = admission.EnterAsync(stop.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Null(await admission.EnterAsync(default));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var replacement = admission.EnterAsync(default).AsTask();
        Assert.False(replacement.IsCompleted);
        first.Dispose();
        first.Dispose();
        using var lease = await replacement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
    }

    /// <summary>超时和取消都要归还等待名额，不能释放持有者的许可。入场后不受原等待时限约束。</summary>
    /// <returns>检查超时、取消、后续请求和重复释放后的许可计数。</returns>
    [Fact]
    public async Task AdmissionDeadlineDoesNotReleaseTheCurrentPayment()
    {
        using var entry = new PaymentAdmission(1, 1);
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => entry.EnterAsync(0, default).AsTask());
        using var first = await entry.EnterAsync(100, watchdog.Token);
        Assert.NotNull(first);
        Assert.Null(await entry.EnterAsync(150, watchdog.Token));
        using var stop = new CancellationTokenSource();
        var waiting = entry.EnterAsync(5000, stop.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Null(await entry.EnterAsync(1000, watchdog.Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var retry = entry.EnterAsync(5000, watchdog.Token).AsTask();
        Assert.False(retry.IsCompleted);
        first.Dispose();
        first.Dispose();
        using var next = await retry;
        Assert.NotNull(next);
    }

    /// <summary>部署时并发数与等待毫秒数必须有效，启动错误应指出应修复的配置键。</summary>
    /// <param name="key">故意设置错误的入口配置项。</param>
    /// <param name="value">超出可用范围的值。</param>
    [Theory]
    [InlineData("Trading:ConcurrentPayments", "0")]
    [InlineData("Trading:ConcurrentPayments", "2147483647")]
    [InlineData("Trading:AdmissionWaitMs", "-1")]
    public void TradingAdmissionRejectsInvalidConfiguration(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            TradingApi.Create(["--" + key, value], TestDatabase.Configure));
        Assert.Contains(key, error.Message);
    }

    /// <summary>只有一个名额时让真实请求在入口超时，检查过载响应、名额回收和再次请求的授权检查。</summary>
    /// <returns>归还名额后匿名请求应被授权层拒绝，不能继续收到队满响应。</returns>
    [DatabaseFact]
    public async Task TradingEndpointTimesOutBeforeIdempotencyAndReclaimsSlot()
    {
        await using var app = TradingApi.Create(["--urls", "http://127.0.0.1:0",
            "--Trading:ConcurrentPayments", "1", "--Trading:AdmissionWaitMs", "100"], TestDatabase.Configure);
        await app.StartAsync();
        using var held = await app.Services.GetRequiredService<PaymentAdmission>().EnterAsync(default);
        Assert.NotNull(held);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        var payment = new PostPayment(21, "P", "M", "deadline-before-claim", 1);
        using var rejected = await client.PostAsJsonAsync("/payments", payment);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Trading.Busy", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("traceId").GetString()));
        held.Dispose();
        using var retry = await client.PostAsJsonAsync("/payments", payment);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        var key = new PaymentPolicy().Describe(payment).Key("single");
        Assert.False(await db.Set<NexDDD.Idempotency.ExecutionRecord>().AnyAsync(x => x.Key == key));
    }

    /// <summary>真实 HTTP 请求在本机容量已满时应收到带追踪标识的过载响应，不进入入账处理器。</summary>
    /// <returns>检查过载协议并释放所有等待者后完成。</returns>
    [DatabaseFact]
    public async Task TradingEndpointReturnsBusyBeforeDatabaseWork()
    {
        await using var app = TradingApi.Create(["--urls", "http://127.0.0.1:0"], TestDatabase.Configure);
        await app.StartAsync();
        var entry = app.Services.GetRequiredService<PaymentAdmission>();
        using var stop = new CancellationTokenSource();
        var calls = Enumerable.Range(0, 76).Select(_ => entry.EnterAsync(stop.Token).AsTask()).ToArray();
        try
        {
            Assert.Equal(12, calls.Count(x => x.IsCompletedSuccessfully));
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
            using var response = await client.PostAsJsonAsync("/payments", new PostPayment(21, "P", "M", "overflow", 1));
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Trading.Busy", result.GetProperty("code").GetString());
            Assert.False(string.IsNullOrEmpty(result.GetProperty("traceId").GetString()));
        }
        finally
        {
            await stop.CancelAsync();
            foreach (var call in calls)
            {
                try { (await call)?.Dispose(); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    /// <summary>强制两次独立宿主抢先提交，验证第二次回滚后才等待，取消不会再执行第三次写入。</summary>
    /// <returns>余额、版本及流水都只包含实际获胜的两笔入账时完成。</returns>
    [DatabaseFact]
    public async Task ConsecutiveConflictsReleaseWorkBeforeCancelableDelay()
    {
        using var probe = new DecisionProbe();
        await using var competitor = QueuedHost();
        var clock = new HoldDelay();
        var services = new ServiceCollection();
        services.AddTrading(TestDatabase.Configure).AddCommandBehavior(typeof(WinTwice));
        services.AddSingleton<TimeProvider>(clock);
        var race = new WinTwice(competitor);
        services.AddSingleton(race);
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var retry = scope.ServiceProvider.GetRequiredService<IConcurrencyRetry>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var original = new PostPayment(21, "P", "M", "repeated", 3);
        var task = retry.SendAsync(original, 2, stop.Token);
        var finished = await Task.WhenAny(clock.Scheduled.Task, task).WaitAsync(stop.Token);
        if (finished == task) await task;
        Assert.Same(clock.Scheduled.Task, finished);
        Assert.InRange((await clock.Scheduled.Task).TotalMilliseconds, 1, 4);
        Assert.Equal(2, race.Calls);
        Assert.Equal(new[] { "scheduled", "scheduled" }, probe.Results("command.retry"));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await AssertState(competitor, 21, 202, 2);
        Assert.Equal(205, (await Send(competitor, original)).Balance);
        await AssertState(competitor, 21, 205, 3);
    }

    /// <summary>在首个执行者读取后用独立连接抢先入账，强制产生真实版本冲突。</summary>
    /// <param name="competitor">不含本测试行为的另一个写入宿主。</param>
    private sealed class WinTwice(IServiceProvider competitor) : ICommandBehavior<PostPayment, Receipt>
    {
        /// <summary>记录已执行的业务尝试总次数。</summary>
        internal int Calls { get; private set; }

        /// <summary>处理后、写入前让竞争者实际更新同一账户。</summary>
        /// <param name="request">可重算的原始请求。</param>
        /// <param name="next">真实记账处理器。</param>
        /// <param name="ct">业务操作的取消信号。</param>
        /// <returns>需要由外层事务检查版本的回执。</returns>
        public async Task<Receipt> InvokeAsync(PostPayment request, Func<CancellationToken, Task<Receipt>> next,
            CancellationToken ct)
        {
            var result = await next(ct);
            if (++Calls <= 2)
                await Send(competitor, request with { PaymentNo = $"winner-{Calls}", Amount = 1 });
            return result;
        }
    }

    /// <summary>捕获显式退避的等待时长，保持计时器挂起直到请求取消，避免依赖机器速度。</summary>
    private sealed class HoldDelay : TimeProvider
    {
        /// <summary>记录首次要求等待的时长。</summary>
        internal TaskCompletionSource<TimeSpan> Scheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>返回只由取消路径释放的计时器，不影响数据库真实事务与时钟读取。</summary>
        /// <param name="callback">延时完成回调。</param>
        /// <param name="state">由延时实现持有的状态。</param>
        /// <param name="dueTime">实际申请的首次延时。</param>
        /// <param name="period">运行时要求的周期。</param>
        /// <returns>等待测试主动取消的计时器。</returns>
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Scheduled.TrySetResult(dueTime);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }
}
