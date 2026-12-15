using NexDDD.Repositories;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Auditing;
using NexDDD.Context;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>用独立账户检测普通审计故障、关键凭证原子性和业务时间的一致性。</summary>
public sealed partial class TradingTests
{
    [DatabaseFact]
    public async Task T07AndT12SeparateOrdinaryAndCriticalAuditFailures()
    {
        var services = new ServiceCollection();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 15, 16, 5, 0, TimeSpan.Zero));
        var sink = new FailedStore();
        var fault = new RejectAudit();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOperationAuditStore>(sink);
        services.AddSingleton<ILogger<OperationAudit>>(sink);
        services.AddTrading(o =>
        {
            TestDatabase.Configure(o);
            o.AddInterceptors(fault);
        });
        await using var host = services.BuildServiceProvider(true);
        using var actor = host.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.User, "audit-user"), "trace-7");
        var payment = new PostPayment(9, "P", "M", "private-payment-number", 100);
        Assert.Equal(300, (await Send(host, payment)).Balance);
        Assert.Equal(1, sink.Warnings);
        Assert.Equal(OperationOutcome.Returned, Assert.Single(sink.Entries).Outcome);
        Assert.DoesNotContain(payment.PaymentNo, string.Join(",", sink.Entries));
        Assert.DoesNotContain(payment.PaymentNo, string.Join(",", sink.Logs));
        Assert.DoesNotContain("普通审计不可用", string.Join(",", sink.Logs));
        Assert.Contains(sink.Logs, line => line.Contains("trace-7"));
        await AssertState(host, 9, 300, 1);
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        var account = await db.Set<Account>().SingleAsync(x => x.Id == 9);
        Assert.Equal("User/audit-user", account.ModifiedBy);
        Assert.Equal("Anonymous", account.CreatedBy);
        Assert.Equal(clock.GetUtcNow(), account.ModifiedAt);
        var item = await db.Set<Ledger>().SingleAsync(x => x.AccountId == 9);
        var audit = await db.Set<AuditEntry>().SingleAsync(x => x.TraceId == "trace-7");
        Assert.Equal(item.Id.ToString(), audit.ResourceId);
        Assert.Equal(item.OccurredAt, audit.OccurredAt);
        Assert.Equal(clock.GetUtcNow(), audit.OccurredAt);
        Assert.Equal(TimeSpan.Zero, audit.OccurredAt.Offset);
        Assert.Equal(16, TimeZoneInfo.ConvertTime(item.OccurredAt, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai")).Day);
        var statement = db.Set<Ledger>().AsNoTracking().Where(x => x.AccountId == 9);
        var local = item.OccurredAt.ToOffset(TimeSpan.FromHours(8));
        Assert.Equal(item.Id, (await statement.WhereInPeriod(x => x.OccurredAt, local, local.AddDays(1)).SingleAsync()).Id);
        Assert.False(await statement.WhereInPeriod(x => x.OccurredAt, local.AddDays(-1), local).AnyAsync());
        Assert.Throws<ArgumentOutOfRangeException>(() => statement.WhereInPeriod(x => x.OccurredAt, local, local));
        Assert.Contains("Balance", audit.Changes);
        Assert.DoesNotContain(payment.PaymentNo, audit.Changes);
        fault.Enabled = true;
        var rejected = payment with { AccountId = 10, PaymentNo = "reject-audit" };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Send(host, rejected));
        Assert.Contains("关键凭证故障", ex.ToString());
        Assert.Equal(OperationOutcome.Failed, sink.Entries.Last().Outcome);
        await AssertState(host, 10, 200, 0);
        Assert.Equal(1, await db.Set<AuditEntry>().CountAsync(x => x.TraceId == "trace-7"));
        var key = new PaymentPolicy().Describe(rejected).Key("single");
        Assert.False(await db.Set<ExecutionRecord>().AnyAsync(x => x.Key == key));
        fault.Enabled = false;
        Assert.Equal(300, (await Send(host, rejected)).Balance);
        await AssertState(host, 10, 300, 1);
    }

    /// <summary>固定交易时钟在上海跨日后的五分钟。</summary>
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>在数据库驱动调用前拒绝写入关键审计表，其余命令保持真实执行。</summary>
    internal sealed class RejectAudit : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        private void Check(DbCommand command)
        {
            if (Enabled && command.CommandText.Contains("INSERT") && command.CommandText.Contains("NexAudit"))
                throw new IOException("关键凭证故障");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>令普通存储持续失败，并从日志接口观察独立的告警次数。</summary>
    private sealed class FailedStore : IOperationAuditStore, ILogger<OperationAudit>
    {
        public List<OperationAudit> Entries { get; } = [];
        public List<string> Logs { get; } = [];
        public int Warnings { get; private set; }
        public Task RecordAsync(OperationAudit entry, CancellationToken ct)
        {
            Entries.Add(entry);
            throw new IOException("普通审计不可用");
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Logs.Add(formatter(state, exception));
            if (level == LogLevel.Warning) Warnings++;
        }
    }
}
