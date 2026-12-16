using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Integration;

namespace NexDDD.Core.Tests;

/// <summary>验证缺失事务能力时启动失败，独立模式按显式契约而非实现类型路由。</summary>
public sealed class PublicationTests
{
    [Fact]
    public async Task MissingCapabilityFailsAndIndependentVersionsPreserveSnapshots()
    {
        Assert.Same(EventContractAttribute.For<First>(), EventContractAttribute.For<First>());
        var services = new ServiceCollection();
        services.AddScoped<IIntegrationTransport, Recorder>();
        services.AddNexDDD().AddIntegrationEvents("testing");
        using (var missing = services.BuildServiceProvider())
            Assert.Throws<InvalidOperationException>(missing.ValidateNexDDD);
        var independent = new ServiceCollection();
        independent.AddScoped<IIntegrationTransport, Recorder>();
        independent.AddNexDDD().AddIntegrationEvents("testing", requireTransaction: false);
        using var host = independent.BuildServiceProvider();
        host.ValidateNexDDD();
        var publisher = host.GetRequiredService<IIntegrationPublisher>();
        var clock = DateTimeOffset.Parse("2026-12-16T00:05:00+08:00");
        var custom = Guid.NewGuid();
        var data = new First([1]);
        await publisher.PublishAsync(data, clock, custom);
        data.Values[0] = 9;
        var generated = await publisher.PublishAsync(new Second(), clock);
        var items = ((Recorder)host.GetRequiredService<IIntegrationTransport>()).Messages;
        Assert.Equal(["reading.posted.v1", "reading.posted.v2"], items.Select(x => x.Topic));
        Assert.Equal(custom, items.First().MessageId);
        Assert.Equal(generated, items.Last().MessageId);
        Assert.NotEqual(Guid.Empty, generated);
        Assert.Equal(TimeSpan.Zero, items.First().OccurredAt.Offset);
        Assert.Equal(1, items.First().Data.GetProperty("Values")[0].GetInt32());
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(new Unnamed(), clock));
    }

    /// <summary>截取独立发布契约，实际事务和投递另由消息集成套件验证。</summary>
    private sealed class Recorder : IIntegrationTransport
    {
        public List<IntegrationEnvelope> Messages { get; } = [];
        public Task PublishAsync(IntegrationEnvelope message, CancellationToken ct)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    /// <summary>第一版带有可修改集合，验证发布后快照不受修改影响。</summary>
    [EventContract("reading.posted", 1)]
    private sealed record First(int[] Values) : IIntegrationEvent;

    /// <summary>第二版使用相同稳定名称并独立路由。</summary>
    [EventContract("reading.posted", 2)]
    private sealed record Second : IIntegrationEvent;

    /// <summary>缺少契约声明的消息必须拒绝发布。</summary>
    private sealed record Unnamed : IIntegrationEvent;
}
