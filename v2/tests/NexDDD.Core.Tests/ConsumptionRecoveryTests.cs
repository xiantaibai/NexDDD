using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Integration;
using NexDDD.UnitOfWork;

namespace NexDDD.Core.Tests;

/// <summary>注入消费阶段故障，核对占位、重投及业务是否已经开始。</summary>
public sealed class ConsumptionRecoveryTests
{
    private readonly IntegrationEnvelope _message = new(Guid.NewGuid(), "balance", 1, DateTimeOffset.UtcNow,
        JsonSerializer.SerializeToElement(new Changed()), null, "accounting", "test", null);

    [Fact]
    public async Task FailedBeginReleasesOnlyThisClaim()
    {
        var probe = new Probe(true);
        using var host = Create(probe);
        var consumer = host.GetRequiredService<IIntegrationConsumer>();
        Assert.Equal(ConsumptionResult.RetryableFailure, await consumer.ConsumeAsync("audit", _message));
        Assert.Null(probe.Pending);
        Assert.Equal(0, probe.Calls);
        Assert.Equal(ConsumptionResult.RetryableFailure, await consumer.ConsumeAsync("audit", _message));
        Assert.Equal(2, probe.Released);
    }

    [Fact]
    public async Task NonTransactionalFailureAfterEffectMustBeVerified()
    {
        var probe = new Probe(false);
        using var host = Create(probe);
        var consumer = host.GetRequiredService<IIntegrationConsumer>();
        Assert.Equal(ConsumptionResult.UnknownOutcome, await consumer.ConsumeAsync("audit", _message));
        Assert.NotNull(probe.Pending);
        Assert.Equal(ConsumptionResult.RetryableFailure, await consumer.ConsumeAsync("audit", _message));
        Assert.Equal(1, probe.Calls);
        Assert.Equal(0, probe.Released);
    }

    private static ServiceProvider Create(Probe probe)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMessageAuthorizer>(probe);
        services.AddSingleton<IUnitOfWorkManager>(probe);
        services.AddSingleton<IIdempotencyStore>(probe);
        services.AddSingleton(probe);
        services.AddNexDDD().AddConsumer<Changed, Probe>("audit", probe.Transactional, true);
        return services.BuildServiceProvider();
    }

    /// <summary>用最小合法信封隔离反序列化与消费事务的故障。</summary>
    [EventContract("balance", 1)]
    private sealed record Changed : IIntegrationEvent;

    /// <summary>记录业务调用次数，分别在事务开始和非事务效果产生后失败。</summary>
    private sealed class Probe(bool transactional) : IMessageAuthorizer, IUnitOfWorkManager, IIntegrationHandler<Changed>, IIdempotencyStore
    {
        public ExecutionRecord? Pending { get; private set; }
        public int Released { get; private set; }
        public int Calls { get; private set; }
        public bool Transactional => transactional;
        public IUnitOfWorkContext? Current => null;
        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct) => throw new TimeoutException();
        public ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct) =>
            new(new ConsumerIdentity(new Actor(ActorKind.Service, "audit"), default));
        public Task HandleAsync(Changed item, IntegrationEnvelope message, CancellationToken ct)
        {
            Calls++;
            throw new TimeoutException();
        }
        public Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct)
        {
            Assert.False(allowTakeover);
            if (Pending != null) return Task.FromResult(ClaimStatus.Processing);
            Pending = claim;
            return Task.FromResult(ClaimStatus.Acquired);
        }
        public Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct) => Task.FromResult(Pending);
        public Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct) => throw new InvalidOperationException();
        public Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct)
        {
            Assert.Equal(Pending, claim);
            Assert.False(ct.CanBeCanceled);
            Pending = null;
            Released++;
            return Task.CompletedTask;
        }
    }
}
