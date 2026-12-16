using DotNetCore.CAP;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Integration;
using NexDDD.Provider.Cap;
using NexDDD.Samples.Trading.Messaging;

namespace NexDDD.Messaging.Tests;

/// <summary>验证启动校验能区分同组重复、桥接遗漏、版本及分组错误。</summary>
public sealed class RouteTests
{
    [Fact]
    public void MatchBothDirectionsWithoutResolvingHandlers()
    {
        var builder = Create().AddCapRoutes<ConsumerHost.Routes>();
        Assert.Throws<InvalidOperationException>(() => builder.AddCapRoutes<ConsumerHost.Routes>());
        using var host = builder.Services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        Assert.Equal(2, host.GetServices<ConsumerRoute>().Count());
        Assert.Contains("report", Failure<Missing>());
        Assert.Contains("v2", Failure<WrongVersion>());
        Assert.Contains("other", Failure<WrongGroup>());
        Assert.Contains("重复", Failure<Duplicate>());
        Assert.Throws<InvalidOperationException>(() => Create().AddConsumer<Conflict, Other>("third"));
    }

    private static INexDddBuilder Create()
    {
        var services = new ServiceCollection();
        services.AddScoped<IMessageAuthorizer>(_ => throw new InvalidOperationException("启动检查不得建立业务身份。"));
        return services.AddNexDDD().AddConsumer<PaymentNotice, DeviceHandler>("device", transactional: false)
            .AddConsumer<PaymentNotice, ReportHandler>("report", transactional: false);
    }

    private static string Failure<T>() where T : class, ICapSubscribe
    {
        using var host = Create().AddCapRoutes<T>().Services.BuildServiceProvider(true);
        return Assert.Throws<InvalidOperationException>(host.ValidateNexDDD).Message;
    }

    /// <summary>声明只有设备组的入口，使报表订阅无路由。</summary>
    private sealed class Missing : ICapSubscribe
    {
        [CapSubscribe(PaymentRoutes.Topic, Group = "device")]
        public void Handle(IntegrationEnvelope item) => throw new InvalidOperationException();
    }

    /// <summary>声明未知版本，验证不会按名称误配。</summary>
    private sealed class WrongVersion : ICapSubscribe
    {
        [CapSubscribe("account.posted.v2", Group = "device")]
        public void Handle(IntegrationEnvelope item) => throw new InvalidOperationException();
    }

    /// <summary>声明未登记的组，防止消息被错误确认。</summary>
    private sealed class WrongGroup : ICapSubscribe
    {
        [CapSubscribe(PaymentRoutes.Topic, Group = "other")]
        public void Handle(IntegrationEnvelope item) => throw new InvalidOperationException();
    }

    /// <summary>为同组同版本声明两次 CAP 特性。</summary>
    private sealed class Duplicate : ICapSubscribe
    {
        [CapSubscribe(PaymentRoutes.Topic, Group = "device")]
        public void First(IntegrationEnvelope item) => throw new InvalidOperationException();
        [CapSubscribe(PaymentRoutes.Topic, Group = "device")]
        public void Second(IntegrationEnvelope item) => throw new InvalidOperationException();
    }

    /// <summary>模拟复用了其他契约名称和版本的非兼容负载。</summary>
    [EventContract(PaymentRoutes.Name, PaymentRoutes.Version)]
    private sealed record Conflict : IIntegrationEvent;

    /// <summary>只参与启动检查的冲突消息入口。</summary>
    private sealed class Other : IIntegrationHandler<Conflict>
    {
        public Task HandleAsync(Conflict item, IntegrationEnvelope message, CancellationToken ct) =>
            throw new InvalidOperationException();
    }
}
