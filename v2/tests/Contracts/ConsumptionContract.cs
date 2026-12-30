using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Integration;
using NexDDD.UnitOfWork;
using System.Text.Json;

namespace NexDDD.Tests.Contracts;

/// <summary>对真实的事务存储与非事务存储复用相同的消费、超时和人工恢复检查。</summary>
internal static class ConsumptionContract
{
    /// <summary>在真实存储上核对占位恢复、两组消费、失败分类和逐次对外报告的诊断结果。</summary>
    /// <param name="builder">已选择数据库或缓存存储的独立宿主构建器。</param>
    /// <param name="transactional">是否能依靠事务回滚确认操作没有生效。</param>
    /// <returns>全部消费和恢复断言完成后结束，测试宿主由本方法释放。</returns>
    internal static async Task Run(INexDddBuilder builder, bool transactional)
    {
        using var probe = new DecisionProbe();
        var clock = new Clock();
        var options = new ConsumerOptions { ProcessingTimeout = TimeSpan.FromSeconds(8), CompletedRetention = TimeSpan.FromHours(4) };
        builder.Services.AddSingleton<TimeProvider>(clock);
        var handler = new Handler();
        builder.Services.AddSingleton(handler);
        builder.Services.AddSingleton<IMessageAuthorizer>(handler);
        builder.AddConsumer<Notice, Handler>("one", options, transactional, true)
            .AddConsumer<Notice, Handler>("two", options, transactional, true);
        await using var host = builder.Services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        var consumer = host.GetRequiredService<IIntegrationConsumer>();
        var message = new IntegrationEnvelope(Guid.NewGuid(), "credit", 1, clock.GetUtcNow(),
            JsonSerializer.SerializeToElement(new Notice(1)), null, "test", "recovery", null);
        var key = ConsumptionKey.Create("one", "single", message);
        await using var scope = host.CreateAsyncScope();
        var store = scope.ServiceProvider.GetProvider<IIdempotencyStore>();
        var recovery = Assert.IsAssignableFrom<IIdempotencyRecovery>(store);
        Assert.Equal(ConsumptionResult.PermanentFailure, await consumer.ConsumeAsync("one", message with
            { MessageId = Guid.Empty }));
        Assert.Equal(ConsumptionResult.PermanentFailure, await consumer.ConsumeAsync("one", message with
            { Data = JsonSerializer.SerializeToElement("invalid") }));
        Assert.Null(await store.InspectAsync(key, default));
        handler.Fail = true;
        var failed = await consumer.ConsumeAsync("one", message);
        handler.Fail = false;
        if (transactional)
        {
            Assert.Equal(ConsumptionResult.RetryableFailure, failed);
            Assert.Null(await store.InspectAsync(key, default));
            // 模拟独立占位成功后进程消失，恢复时从新作用域读取持久化快照。
            await using var abandoned = host.CreateAsyncScope();
            var claim = new ExecutionRecord(key, Guid.NewGuid().ToString("N"),
                IdempotencyRule.Digest(message.Topic, message.Data.GetRawText()), clock.Now.AddSeconds(8), false);
            Assert.Equal(ClaimStatus.Acquired, await abandoned.ServiceProvider.GetProvider<IIdempotencyStore>().ClaimAsync(claim, false, default));
        }
        else Assert.Equal(ConsumptionResult.UnknownOutcome, failed);

        var pending = (await store.InspectAsync(key, default))!;
        Assert.Equal(clock.Now.AddSeconds(8), pending.Until);
        Assert.False(await recovery.ResolveAsync(pending, VerifiedOutcome.NoEffect, options.CompletedRetention));
        clock.Now = clock.Now.AddSeconds(9);
        Assert.Equal(ConsumptionResult.UnknownOutcome, await consumer.ConsumeAsync("one", message));
        Assert.Equal(1, handler.Calls);
        Assert.False(await recovery.ResolveAsync(pending with { Owner = "stale" }, VerifiedOutcome.NoEffect, options.CompletedRetention));
        Assert.False(await recovery.ResolveAsync(pending with { Fingerprint = "other" }, VerifiedOutcome.Applied, options.CompletedRetention));
        var evidence = transactional ? VerifiedOutcome.NoEffect : VerifiedOutcome.Applied;
        Assert.True(await recovery.ResolveAsync(pending, evidence, options.CompletedRetention));
        if (transactional) Assert.Equal(ConsumptionResult.Success, await consumer.ConsumeAsync("one", message));
        Assert.False(await recovery.ResolveAsync(pending, VerifiedOutcome.NoEffect, options.CompletedRetention));
        Assert.Equal(ConsumptionResult.AlreadyProcessed, await consumer.ConsumeAsync("one", message));
        Assert.Equal(ConsumptionResult.Success, await consumer.ConsumeAsync("two", message));
        Assert.Equal(clock.Now.AddHours(4), (await store.InspectAsync(key, default))!.Until);
        Assert.Equal(transactional ? 3 : 2, handler.Calls);
        Assert.Equal(transactional
                ? new[] { "permanent", "permanent", "retryable", "unknown", "success", "duplicate", "success" }
                : new[] { "permanent", "permanent", "unknown", "unknown", "duplicate", "success" },
            probe.Results("message.consume"));
        var claims = probe.Results("message.claim");
        Assert.Contains("acquired", claims);
        Assert.Contains("completed", claims);
        Assert.Contains("uncertain", claims);
    }

    /// <summary>为两种存储提供毫秒精度的可推进时钟。</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>以同一版本的入账通知核对不同消费组的独立性。</summary>
    [EventContract("credit", 1)]
    private sealed record Notice(int Account) : IIntegrationEvent;

    /// <summary>在业务入口模拟执行中断，计数用于识别未经核实的再次执行。</summary>
    private sealed class Handler : IMessageAuthorizer, IIntegrationHandler<Notice>
    {
        public int Calls;
        public bool Fail;
        public ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct) =>
            new(new ConsumerIdentity(new Actor(ActorKind.Service, "ledger"), default));
        public Task HandleAsync(Notice item, IntegrationEnvelope message, CancellationToken ct)
        {
            Calls++;
            if (Fail) throw new OperationCanceledException();
            return Task.CompletedTask;
        }
    }
}
