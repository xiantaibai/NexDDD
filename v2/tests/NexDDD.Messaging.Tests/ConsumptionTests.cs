using OpenTelemetry;
using NexDDD.Observability;
using OpenTelemetry.Trace;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Integration;
using NexDDD.Locking;
using NexDDD.Samples.Trading.Messaging;
using NexDDD.UnitOfWork;
using Npgsql;
using StackExchange.Redis;

namespace NexDDD.Messaging.Tests;

/// <summary>以实际 CAP 接收状态、业务表与 Redis 锁验证两组独立处理、失去确认、取消和失败通知。</summary>
public sealed class ConsumptionTests
{
    [MessagingFact]
    public async Task T10T11TwoGroupsCancelReplayAndUnknownCommit()
    {
        var telemetry = new Telemetry();
        var observations = new Observations();
        using var host = ConsumerHost.Create(services =>
        {
            services.AddNexDDD().AddNexDddTelemetry();
            services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(new SimpleActivityExportProcessor(telemetry)));
            var original = services.Single(s => s.ServiceType == typeof(IIntegrationConsumer)).ImplementationType!;
            services.AddSingleton<IIntegrationConsumer>(sp => new LoseAck(
                (IIntegrationConsumer)ActivatorUtilities.CreateInstance(sp, original), observations));
            services.AddSingleton(observations);
            services.AddSingleton<IDeliveryFailureSink, BrokenAlarm>();
            services.AddSingleton<IDeliveryFailureSink>(observations);
            services.AddScoped<IConsumptionBehavior<PaymentNotice>, CancelOnce>();
        }, new LoseCommitConfirmation(observations));
        await ConsumerHost.InitializeAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetProvider<IIntegrationTransport>();
        var input = Message("redelivery", 1) with { TraceParent = "00-91bd87f21e3445f1a56697ad823c234c-68c62f3198bcf551-01" };
        await publisher.PublishAsync(input, default);
        await WaitForSuccess("redelivery", 2, observations);
        telemetry.AssertTrace(input.TraceParent, "message.consume", "command", "db.commit");
        Assert.Contains(("device", "redelivery", ConsumptionResult.AlreadyProcessed), observations.Statuses);
        await publisher.PublishAsync(input with { MessageId = Guid.NewGuid() }, default);
        await WaitForSuccess("redelivery", 4, observations);
        await AssertRows(host, 1, 1);
        await publisher.PublishAsync(Message("cancel-once", 2), default);
        await observations.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            await using var check = new NpgsqlConnection(ConsumerHost.Connection);
            await check.OpenAsync();
            await using var state = new NpgsqlCommand(
                """SELECT count(*) FROM cap.received WHERE "Group" LIKE 'device%' AND "StatusName" = 'Succeeded' AND "Content" LIKE '%cancel-once%'""", check);
            Assert.Equal(0L, await state.ExecuteScalarAsync());
            await using var pending = new NpgsqlCommand("""SELECT count(*) FROM "Instruction" WHERE "TenantId" = 2""", check);
            Assert.Equal(0L, await pending.ExecuteScalarAsync());
        }
        finally { observations.AllowRetry.TrySetResult(); }
        await WaitForSuccess("cancel-once", 2, observations);
        Assert.Contains(("device", "cancel-once", ConsumptionResult.RetryableFailure), observations.Statuses);
        Assert.Equal(1, observations.Cancellations);
        await AssertRows(host, 2, 1);
        await publisher.PublishAsync(Message("outcome-unknown", 1), default);
        await WaitForSuccess("outcome-unknown", 2, observations);
        Assert.Contains(("device", "outcome-unknown", ConsumptionResult.UnknownOutcome), observations.Statuses);
        Assert.Contains(("device", "outcome-unknown", ConsumptionResult.AlreadyProcessed), observations.Statuses);
        await AssertRows(host, 1, 2);
        Assert.True(observations.CheckedLock >= 4);
        var invalid = Message("denied", 1) with { Source = "untrusted" };
        await publisher.PublishAsync(invalid, default);
        var failed = await observations.Failure.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal("account.posted.v1", failed.Topic);
        Assert.Contains(("device", "denied", ConsumptionResult.PermanentFailure), observations.Statuses);
        Assert.Equal(TenantKind.Unresolved, scope.ServiceProvider.GetRequiredService<ICurrentTenant>().Tenant.Kind);
        await AssertRows(host, 1, 2);
        await host.StopAsync();
        await CheckBeginRetry();
    }

    private static async Task CheckBeginRetry()
    {
        var fault = new FailFirstBegin();
        using var host = ConsumerHost.Create(services => services.AddSingleton<IConsumptionBehavior<PaymentNotice>>(fault), fault);
        var consumer = host.Services.GetRequiredService<IIntegrationConsumer>();
        var message = Message("begin-once", 2);
        Assert.Equal(ConsumptionResult.RetryableFailure, await consumer.ConsumeAsync("device", message));
        Assert.True(fault.Failed);
        Assert.Equal(0, fault.Calls);
        Assert.Equal(ConsumptionResult.Success, await consumer.ConsumeAsync("device", message));
        Assert.Equal(ConsumptionResult.AlreadyProcessed, await consumer.ConsumeAsync("device", message));
        Assert.Equal(1, fault.Calls);
        Assert.Equal(ConsumptionResult.Success, await consumer.ConsumeAsync("report", message));
        Assert.Equal(ConsumptionResult.AlreadyProcessed, await consumer.ConsumeAsync("report", message));
        Assert.Equal(2, fault.Calls);
        var key = new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!).BusinessKey;
        await using var db = new NpgsqlConnection(ConsumerHost.Connection);
        await db.OpenAsync();
        foreach (var table in new[] { "Instruction", "Report" })
        {
            await using var query = new NpgsqlCommand(
                $"""SELECT count(*) FROM "{table}" WHERE "TenantId" = 2 AND "BusinessKey" = @key""", db);
            query.Parameters.AddWithValue("key", key);
            Assert.Equal(1L, await query.ExecuteScalarAsync());
        }
    }

    /// <summary>只中断首次显式事务启动，并统计两组实际进入处理器的次数。</summary>
    private sealed class FailFirstBegin : DbTransactionInterceptor, IConsumptionBehavior<PaymentNotice>
    {
        public bool Failed;
        public int Calls;
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData data, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            if (Failed || data.Context!.ChangeTracker.HasChanges()) return new(result);
            Failed = true;
            throw new TimeoutException();
        }

        public Task InvokeAsync(PaymentNotice item, IntegrationEnvelope message, Func<CancellationToken, Task> next, CancellationToken ct)
        {
            Calls++;
            return next(ct);
        }
    }

    /// <summary>第一个告警通道不可用时，后续运维通道仍必须收到真实 CAP 耗尽通知。</summary>
    private sealed class BrokenAlarm : IDeliveryFailureSink
    {
        public void Notify(DeliveryFailure failure) => throw new IOException("告警通道不可用。");
    }

    [Fact]
    public void RejectDuplicateGroupAndContract()
    {
        var builder = new ServiceCollection().AddNexDDD().AddConsumer<PaymentNotice, DeviceHandler>("group");
        Assert.Throws<InvalidOperationException>(() => builder.AddConsumer<PaymentNotice, ReportHandler>("group"));
    }

    private static IntegrationEnvelope Message(string number, long tenant) => new(Guid.NewGuid(), "account.posted", 1,
        DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(new PaymentNotice(number, 3, 100, false)),
        tenant, "trading", number, null);

    private static async Task WaitForSuccess(string number, int expected, Observations observations)
    {
        await using var db = new NpgsqlConnection(ConsumerHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand(
            "SELECT count(*) FROM cap.received WHERE \"StatusName\" = 'Succeeded' AND \"Content\" LIKE @number", db);
        query.Parameters.AddWithValue("number", "%" + number + "%");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(40);
        while ((long)(await query.ExecuteScalarAsync())! < expected)
        {
            if (DateTimeOffset.UtcNow > deadline)
                Assert.Fail("未收到预期成功记录。" + string.Join(",", observations.Statuses));
            await Task.Delay(100);
        }
    }

    private static async Task AssertRows(IHost host, long tenant, int count)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
        await sp.GetRequiredService<ITenantScope>().RunAsync(TenantScope.For(tenant), async (inner, ct) =>
        {
            var db = inner.GetRequiredService<ConsumerDb>();
            Assert.Equal(count, await db.Set<Instruction>().CountAsync(ct));
            Assert.Equal(count, await db.Set<Report>().CountAsync(ct));
            Assert.Equal(100 * count, await db.Set<Report>().SumAsync(x => x.Amount, ct));
        });
    }

    /// <summary>在独立线程安全容器内观察不同组的实际处理状态与终止通知。</summary>
    private sealed class Observations : IDeliveryFailureSink
    {
        internal readonly ConcurrentQueue<(string, string, ConsumptionResult)> Statuses = new();
        internal readonly TaskCompletionSource<DeliveryFailure> Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource RetryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AllowRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CheckedLock, Cancellations, LostAck, LostCommit;
        public void Notify(DeliveryFailure failure) => Failure.TrySetResult(failure);
    }

    /// <summary>首次设备组确认前制造失败，CAP 的重试必须回到同组已处理分支。</summary>
    private sealed class LoseAck(IIntegrationConsumer inner, Observations observations) : IIntegrationConsumer
    {
        public async Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct)
        {
            if (group == "device" && message.CorrelationId == "cancel-once" && observations.Cancellations > 0)
            {
                observations.RetryStarted.TrySetResult();
                await observations.AllowRetry.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            var result = await inner.ConsumeAsync(group, message, ct);
            observations.Statuses.Enqueue((group, message.CorrelationId, result));
            if (group == "device" && message.CorrelationId == "redelivery" && result == ConsumptionResult.Success &&
                Interlocked.Exchange(ref observations.LostAck, 1) == 0)
                throw new IOException("模拟消费完成后丢失确认。");
            return result;
        }
    }

    /// <summary>在命令返回后检查 Redis 执行权，在同一消费事务提前保存后主动取消一次。</summary>
    private sealed class CancelOnce(ConsumerDb db, IUnitOfWorkManager manager, IConnectionMultiplexer redis,
        Observations observations, ICurrentContext current) : IConsumptionBehavior<PaymentNotice>
    {
        public async Task InvokeAsync(PaymentNotice item, IntegrationEnvelope message, Func<CancellationToken, Task> next, CancellationToken ct)
        {
            Assert.Equal(message.TenantId, current.Tenant.Id);
            Assert.Equal(ActorKind.Service, current.Actor.Kind);
            Assert.NotNull(current.TraceId);
            await next(ct);
            if (!db.ChangeTracker.Entries<Instruction>().Any()) return;
            var rule = ((ICommandLockPolicy<CreateInstruction>)new InstructionPolicy()).Describe(new CreateInstruction(item));
            var key = "nexddd:lock:" + rule.Key("tenant/" + current.RequireId());
            Assert.True(await redis.GetDatabase().KeyExistsAsync(key));
            Interlocked.Increment(ref observations.CheckedLock);
            if (item.PaymentNo != "cancel-once" || Interlocked.Exchange(ref observations.Cancellations, 1) != 0) return;
            await manager.Current!.SaveChangesAsync(ct);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>在数据库事务已提交后丢失确认，后续请求只能依据已提交的消费记录确认。</summary>
    private sealed class LoseCommitConfirmation(Observations observations) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            var key = new CreateInstruction(new PaymentNotice("outcome-unknown", 3, 100, false)).BusinessKey;
            if (data.Context is ConsumerDb db && db.ChangeTracker.Entries<Instruction>().Any(e => e.Entity.BusinessKey == key)
                && Interlocked.Exchange(ref observations.LostCommit, 1) == 0)
                throw new IOException("模拟提交确认丢失。");
            return Task.CompletedTask;
        }
    }
}
