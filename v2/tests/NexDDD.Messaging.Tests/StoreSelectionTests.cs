using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Idempotency;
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
    /// <summary>从同一服务集合构建两个宿主，后续更换默认存储不能改变已构建容器的事务检查。</summary>
    [Fact]
    public void StoreMetadataBelongsToItsHost()
    {
        var services = new ServiceCollection();
        services.AddScoped<IMessageAuthorizer>(_ => throw new InvalidOperationException("禁止创建鉴权服务。"));
        services.AddScoped<IUnitOfWorkManager>(_ => throw new InvalidOperationException("禁止开启工作单元。"));
        services.AddSingleton<IConnectionMultiplexer>(_ => throw new InvalidOperationException("禁止连接 Redis。"));
        var builder = services.AddNexDDD().AddConsumer<PaymentNotice, DeviceHandler>("meter", true, true)
            .AddRedisIdempotency();
        using var first = services.BuildServiceProvider(true);
        services.RemoveAll<IIdempotencyStore>();
        builder.AddDatabaseIdempotency();
        using var second = services.BuildServiceProvider(true);
        second.ValidateNexDDD();
        var error = Assert.Throws<InvalidOperationException>(first.ValidateNexDDD);
        Assert.Contains("AddDatabaseIdempotency", error.Message);
    }

    /// <summary>选项和旧布尔参数共享能力检查，防止在非事务消费中误启用命令保护。</summary>
    [Fact]
    public void OptionsPreserveDefaultsAndRequireMatchingCapabilities()
    {
        var services = new ServiceCollection();
        services.AddScoped<IMessageAuthorizer>(_ => throw new InvalidOperationException("校验不应创建业务实例。"));
        var builder = services.AddNexDDD();
        var defaults = new ConsumerOptions();
        Assert.True(defaults.Transactional);
        Assert.False(defaults.Deduplicate);
        Assert.False(defaults.ProtectCommands);
        Assert.Throws<ArgumentException>(() => builder.AddConsumer<PaymentNotice, DeviceHandler>("meter",
            new ConsumerOptions { Deduplicate = true }, transactional: false));
        Assert.Throws<InvalidOperationException>(() => builder.AddConsumer<PaymentNotice, DeviceHandler>("meter",
            new ConsumerOptions { Transactional = false, ProtectCommands = true }));
        builder.AddConsumer<PaymentNotice, DeviceHandler>("meter",
            new ConsumerOptions { Transactional = false, Deduplicate = true });
        using var missing = services.BuildServiceProvider(true);
        Assert.Contains("IIdempotencyStore", Assert.Throws<InvalidOperationException>(missing.ValidateNexDDD).Message);
        builder.AddRedisIdempotency();
        services.AddSingleton<IConnectionMultiplexer>(_ => throw new InvalidOperationException("校验不应连接 Redis。"));
        using var configured = services.BuildServiceProvider(true);
        configured.ValidateNexDDD();
    }

    /// <summary>默认存储与消费事务模式冲突时应指出实际配置和修复入口。</summary>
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

    /// <summary>通过不同去重和事务组合检查只校验订阅用到的默认存储。</summary>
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

    /// <summary>构建禁止实际建连的容器，供测试核对命名及默认存储的选择。</summary>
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
