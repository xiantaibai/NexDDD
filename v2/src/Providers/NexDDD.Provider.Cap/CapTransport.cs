using DotNetCore.CAP;
using NexDDD.DependencyInjection;
using NexDDD.Integration;

namespace NexDDD.Provider.Cap;

/// <summary>由 CAP 独立持久化消息，禁止意外借用环境事务改变即时发布语义。</summary>
internal sealed class CapTransport(ICapPublisher publisher) : IIntegrationTransport
{
    public Task PublishAsync(IntegrationEnvelope message, CancellationToken ct)
    {
        if (publisher.Transaction != null)
            throw new InvalidOperationException("独立发布不能复用已有 CAP 事务。");
        return publisher.PublishAsync(message.Topic, message, cancellationToken: ct);
    }
}

/// <summary>只注册 CAP 发送能力，存储和传输由应用通过官方 AddCap 配置。</summary>
public static class CapExtensions
{
    public static INexDddBuilder AddCapTransport(this INexDddBuilder builder) =>
        builder.RequireProvider<ICapPublisher>().AddProvider<IIntegrationTransport, CapTransport>();
}
