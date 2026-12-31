using OpenTelemetry;
using NexDDD.Observability;
using OpenTelemetry.Trace;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexDDD.Auditing;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Integration;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Samples.Trading.Messaging;
using NexDDD.UnitOfWork;
using Npgsql;

namespace NexDDD.Messaging.Tests;

/// <summary>仅在本机专用 PostgreSQL 和 RabbitMQ 已分配时运行消息验证。</summary>
public sealed class MessagingFactAttribute : FactAttribute
{
    /// <summary>只在脚本准备好临时消息环境时启用真实投递检查。</summary>
    public MessagingFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NEXDDD_AMQP_PORT") is null)
            Skip = "请执行 eng/with-messaging.sh。";
    }
}

/// <summary>从真实交易及 CAP 待发表验证回滚、即时发布、提交后进程退出和重启投递。</summary>
public sealed class PublicationTests
{
    /// <summary>无效容量、超大批次和调用方取消均须在读取发件箱之前返回，不能调用付款逻辑。</summary>
    /// <returns>未分配数据库的常规测试也应完成，任何业务调用都会导致失败。</returns>
    [Fact]
    public async Task InvalidOrCancelledOutboxBatchesNeverBeginPayment()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutboxAdmission(0));
        var admission = new OutboxAdmission(8);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            admission.TrySubmitAsync(0, _ => throw new InvalidOperationException()));
        Assert.False(await admission.TrySubmitAsync(9, _ => throw new InvalidOperationException()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            admission.TrySubmitAsync(1, _ => throw new InvalidOperationException(), new CancellationToken(true)));
    }

    /// <summary>在隔离消息服务中检查遥测注册、业务提交和进程恢复后的可靠投递。</summary>
    [MessagingFact]
    public async Task T04T07T09T12AtomicPublicationAndProcessRecovery()
    {
        var telemetry = new Telemetry();
        var failure = new RejectAudit();
        var ordinary = new RejectOrdinary();
        using (var host = MessagingHost.Create(nex =>
        {
            Assert.Same(nex, nex.AddTelemetry());
            nex.Services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(new SimpleActivityExportProcessor(telemetry)));
            nex.AddHandler<NestedFailure>().AddCommandBehavior(typeof(FailAfterSave));
            nex.Services.AddSingleton<IOperationAuditStore>(ordinary);
            nex.Services.AddSingleton<TimeProvider>(new BusinessClock());
        }, failure))
        {
            await using var setup = host.Services.CreateAsyncScope();
            var db = setup.ServiceProvider.GetRequiredService<TradingContext>();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Account(1, 200));
            await db.SaveChangesAsync();
            await host.StartAsync();
            await MessagingHost.WaitForQueuesAsync("verification.v1");
            // 同一个发件箱入口不能并发分配相同余量，业务异常后原批次占用的名额必须归还。
            var admission = new OutboxAdmission(8);
            await Assert.ThrowsAsync<IOException>(() => admission.TrySubmitAsync(8, async ct =>
            {
                Assert.False(await admission.TrySubmitAsync(1, _ => throw new InvalidOperationException(), ct));
                throw new IOException("模拟入账前的本地异常");
            }));
            await Assert.ThrowsAsync<RollbackOnlyException>(() => Post(host, "nested"));
            await VerifyRolledBack(db, "nested");
            failure.Enabled = true;
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => Post(host, "audit"));
            Assert.Contains("拒绝关键审计", ex.ToString());
            await VerifyRolledBack(db, "audit");
            failure.Enabled = false;
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE cap.published ADD CONSTRAINT simulated_rejection CHECK (\"Content\" NOT LIKE '%reject-registration%')");
            var rejected = await Assert.ThrowsAnyAsync<Exception>(() => Post(host, "reject-registration"));
            Assert.Contains("simulated_rejection", rejected.ToString());
            await VerifyRolledBack(db, "reject-registration");
            Assert.True(await admission.TrySubmitAsync(1, async _ =>
            {
                Assert.Equal(300, (await Post(host, "ordinary")).Balance);
            }));
            Assert.True(ordinary.Attempts > 0);
            var message = await host.Services.GetRequiredService<Deliveries>().NextAsync("ordinary");
            var journal = await db.Set<AuditEntry>().SingleAsync();
            var ledger = await db.Set<Ledger>().SingleAsync();
            telemetry.AssertTrace(message.TraceParent, "command", "message.publish", "cap.register", "db.commit", "cap.flush");
            Assert.Equal(BusinessClock.Instant, message.OccurredAt);
            Assert.Equal(message.OccurredAt, journal.OccurredAt);
            Assert.Equal(message.OccurredAt, ledger.OccurredAt);
            Assert.Equal(16, TimeZoneInfo.ConvertTime(message.OccurredAt, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai")).Day);
            var publisher = setup.ServiceProvider.GetRequiredService<IIntegrationPublisher>();
            var delivery = host.Services.GetRequiredService<Deliveries>();
            var id = Guid.NewGuid();
            await publisher.PublishAsync(new PaymentNotice("standalone", 1, 10, false), message.OccurredAt, id);
            Assert.Equal(id, (await delivery.NextAsync("standalone")).MessageId);
            await using (var unit = await setup.ServiceProvider.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
            {
                await publisher.PublishAsync(new PaymentNotice("discard", 1, 10, false), message.OccurredAt);
                await publisher.PublishNowAsync(new PaymentNotice("now", 1, 10, false), message.OccurredAt);
                Assert.Equal("account.posted.v1", (await delivery.NextAsync("now")).Topic);
            }
            Assert.Equal(3, await PublishedCount());
            await host.StopAsync();
        }

        using (var missing = MessagingHost.Create(adapter: false))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Post(missing, "missing"));
            Assert.Contains("事务适配器", ex.Message);
            Assert.Equal(3, await PublishedCount());
        }

        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.ArgumentList.Add(typeof(MessagingHost).Assembly.Location);
        start.ArgumentList.Add("--interrupt-after-commit");
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(); }
        Assert.Equal(72, child.ExitCode);
        Assert.Equal(4, await PublishedCount());
        var original = await Scheduled();
        var restart = Stopwatch.StartNew();
        using var recovery = MessagingHost.Create();
        await recovery.StartAsync();
        var recovered = await recovery.Services.GetRequiredService<Deliveries>().NextAsync("interrupt");
        Console.WriteLine($"恢复投递耗时 {restart.Elapsed.TotalMilliseconds:F1} 毫秒。");
        Assert.Equal(original.MessageId, recovered.MessageId);
        Assert.Equal(original.OccurredAt, recovered.OccurredAt);
        Assert.Equal(original.Data.GetRawText(), recovered.Data.GetRawText());
        await using var fresh = recovery.Services.CreateAsyncScope();
        var reader = fresh.ServiceProvider.GetRequiredService<TradingContext>();
        Assert.Equal(400, (await reader.Set<Account>().SingleAsync()).Balance);
        Assert.Equal(2, await reader.Set<Ledger>().CountAsync());
        Assert.Equal(2, await reader.Set<AuditEntry>().CountAsync());
        await recovery.StopAsync();
    }

    /// <summary>在独立作用域按给定流水号入账并返回交易回执。</summary>
    private static async Task<Receipt> Post(IHost host, string number)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandDispatcher>()
            .SendAsync(new PostPayment(1, "P", "M", number, 100));
    }

    /// <summary>重新读取账户、流水和审计记录以核对事务回滚。</summary>
    private static async Task VerifyRolledBack(TradingContext db, string key)
    {
        db.ChangeTracker.Clear();
        Assert.Equal(200, (await db.Set<Account>().SingleAsync()).Balance);
        Assert.False(await db.Set<Ledger>().AnyAsync(x => x.PaymentNo == key));
        Assert.Empty(await db.Set<AuditEntry>().ToListAsync());
        Assert.Empty(await db.Set<ExecutionRecord>().ToListAsync());
        Assert.Equal(0, await PublishedCount());
    }

    /// <summary>使用全新连接统计已经提交的待发消息。</summary>
    private static async Task<long> PublishedCount()
    {
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT count(*) FROM cap.published", db);
        return (long)(await query.ExecuteScalarAsync())!;
    }

    /// <summary>从发件箱读取待投递的信封以检查持久化内容。</summary>
    private static async Task<IntegrationEnvelope> Scheduled()
    {
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT \"Content\" FROM cap.published WHERE \"StatusName\" = 'Scheduled' AND \"Content\" LIKE '%interrupt%'", db);
        var text = (string)(await query.ExecuteScalarAsync())!;
        var json = JsonDocument.Parse(text).RootElement;
        var value = json.EnumerateObject().Single(p => p.Name.Equals("value", StringComparison.OrdinalIgnoreCase)).Value;
        return value.Deserialize<IntegrationEnvelope>(JsonSerializerOptions.Web)!;
    }

    /// <summary>表示提前保存后需要拒绝的内部动作。</summary>
    private sealed record Fail : ICommand;

    /// <summary>在内层抛出可识别错误以验证仅回滚标记。</summary>
    private sealed class NestedFailure : ICommandHandler<Fail>
    {
        /// <summary>故意拒绝内层命令，验证外层无法提交失败的业务。</summary>
        public Task HandleAsync(Fail request, CancellationToken ct) => throw new ArgumentException("内部操作失败。");
    }

    /// <summary>确认提前保存已产生事务内凭证但尚无待发消息，再捕获内部失败。</summary>
    private sealed class FailAfterSave(ICommandDispatcher commands, IUnitOfWorkManager manager, TradingContext db)
        : ICommandBehavior<PostPayment, Receipt>
    {
        /// <summary>提前保存并触发嵌套失败，验证审计记录与消息的事务边界。</summary>
        public async Task<Receipt> InvokeAsync(PostPayment request, Func<CancellationToken, Task<Receipt>> next, CancellationToken ct)
        {
            var result = await next(ct);
            if (request.PaymentNo == "nested")
            {
                await manager.Current!.SaveChangesAsync(ct);
                Assert.Single(await db.Set<AuditEntry>().ToListAsync(ct));
                Assert.Equal(0, await PublishedCount());
                await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(new Fail(), ct));
            }
            return result;
        }
    }

    /// <summary>在当前事务登记 CAP 消息之后阻止关键凭证插入，验证待发表也回滚。</summary>
    private sealed class RejectAudit : DbCommandInterceptor
    {
        /// <summary>为真时拦截关键凭证插入以触发回滚。</summary>
        public bool Enabled { get; set; }
        /// <summary>在同一连接核实消息已登记，随后拒绝关键凭证写入。</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (Enabled && command.CommandText.Contains("INSERT") && command.CommandText.Contains("NexAudit"))
            {
                using var verify = command.Connection!.CreateCommand();
                verify.Transaction = command.Transaction;
                verify.CommandText = "SELECT count(*) FROM cap.published";
                Assert.Equal(1L, verify.ExecuteScalar());
                throw new IOException("拒绝关键审计");
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>独立普通审计持续不可用，不能阻断到账或发布。</summary>
    private sealed class RejectOrdinary : IOperationAuditStore
    {
        /// <summary>普通审计存储收到的实际写入次数。</summary>
        public int Attempts { get; private set; }
        /// <summary>记录尝试次数并报告普通审计故障，检查已提交结果仍能返回。</summary>
        public Task RecordAsync(OperationAudit entry, CancellationToken ct)
        {
            Attempts++;
            throw new IOException("普通审计失败。");
        }
    }

    /// <summary>注入上海跨日时刻以核实账务和消息没有分别采集时间。</summary>
    private sealed class BusinessClock : TimeProvider
    {
        public static readonly DateTimeOffset Instant = new(2026, 12, 15, 16, 5, 0, TimeSpan.Zero);
        /// <summary>返回测试指定的时间，固定消息和审计的时间基准。</summary>
        public override DateTimeOffset GetUtcNow() => Instant;
    }
}
