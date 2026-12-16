using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Integration;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Provider.Redis;
using NexDDD.Samples.Trading.Messaging;
using NexDDD.UnitOfWork;
using StackExchange.Redis;

namespace NexDDD.Messaging.Tests;

/// <summary>用拒绝实例化的依赖验证配置检查只读取实际默认存储的能力。</summary>
public sealed class StoreSelectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectIncompatibleStore(bool transaction)
    {
        using var host = Create(transaction, true, !transaction);
        var error = Assert.Throws<InvalidOperationException>(host.ValidateNexDDD).Message;
        Assert.Contains("meter", error);
        Assert.Contains(PaymentRoutes.Topic, error);
        Assert.Contains($"需要 Transactional={transaction}", error);
        Assert.Contains($"实际 Transactional={!transaction}", error);
        Assert.Contains(transaction ? "AddDatabaseIdempotency" : "AddRedisIdempotency", error);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public void AcceptSelectedStoreOnly(bool transaction, bool deduplicate, bool database)
    {
        using var host = Create(transaction, deduplicate, database);
        host.ValidateNexDDD();
    }

    private static ServiceProvider Create(bool transaction, bool deduplicate, bool database)
    {
        var services = new ServiceCollection();
        services.AddScoped<IMessageAuthorizer>(_ => throw new Exception());
        services.AddScoped<IUnitOfWorkManager>(_ => throw new Exception());
        services.AddSingleton<IConnectionMultiplexer>(_ => throw new Exception());
        services.AddScoped<DeviceHandler>(_ => throw new Exception());
        var builder = services.AddNexDDD().AddConsumer<PaymentNotice, DeviceHandler>("meter", transaction, deduplicate);
        if (database) builder.AddDatabaseIdempotency().AddRedisIdempotency("other");
        else builder.AddRedisIdempotency().AddDatabaseIdempotency("other");
        return services.BuildServiceProvider(true);
    }
}
