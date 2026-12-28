using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Database.Tests;

/// <summary>核对标准保护行为与默认工作单元的注册边界，无需访问外部资源。</summary>
public sealed class BuilderTests
{
    /// <summary>跨组件适配器的新旧写上下文入口必须指向本作用域同一实例，不连接数据库。</summary>
    [Fact]
    public void BothNamesResolveTheSameWriteContext()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddEntityFrameworkCore<TradingContext>(_ => { });
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.Same(sp.GetNexDddWriteContext(), sp.GetWriteDbContext());
        Assert.Same(sp.GetRequiredService<TradingContext>(), sp.GetWriteDbContext());
    }

    /// <summary>启动前诊断上下文生命周期冲突、重复配置以及缺失的锁实现。</summary>
    [Fact]
    public void CheckLifetimeAndPolicyDependenciesBeforeFirstRequest()
    {
        var wrong = new ServiceCollection();
        wrong.AddSingleton<TradingContext>();
        Assert.Contains("Scoped", Assert.Throws<InvalidOperationException>(() =>
            wrong.AddNexDDD().AddEntityFrameworkCore<TradingContext>(_ => { })).Message);
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddEntityFrameworkCore<TradingContext>(_ => { })
            .AddCommandLock<PostPayment, Policy>().AddIdempotencyPolicy<PostPayment, PaymentPolicy>()
            .AddDatabaseIdempotency();
        Assert.Throws<InvalidOperationException>(() => builder.AddEntityFrameworkCore<TradingContext>(_ => { }));
        Assert.Throws<InvalidOperationException>(() => builder.AddDatabaseIdempotency());
        using var host = services.BuildServiceProvider(true);
        Assert.Contains("IDistributedLock", Assert.Throws<InvalidOperationException>(host.ValidateNexDDD).Message);
    }

    /// <summary>迟注册验证应自动前移。用重复工作单元验证启动时仍能诊断非法顺序且不会打开数据库。</summary>
    [Fact]
    public void LateValidationIsDiagnosedWithoutOpeningDatabase()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddEntityFrameworkCore<TradingContext>(_ => throw new InvalidOperationException("不应打开数据库"))
            .AddDatabaseIdempotency().AddValidation();
        using var valid = services.BuildServiceProvider(true);
        valid.ValidateNexDDD();
        Assert.Throws<InvalidOperationException>(() => builder.AddValidation());
        builder.AddCommandBehavior(typeof(UnitOfWorkBehavior<,>));
        using var host = services.BuildServiceProvider(true);
        Assert.Contains("AddValidation", Assert.Throws<InvalidOperationException>(host.ValidateNexDDD).Message);
    }

    /// <summary>分别核对缺少事务管理器和缺少幂等存储的配置错误。</summary>
    [Fact]
    public void StoreNeedsUnitOfWorkAndPolicyNeedsStore()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddDatabaseIdempotency();
        using var first = services.BuildServiceProvider(true);
        Assert.Contains(nameof(IUnitOfWorkManager), Assert.Throws<InvalidOperationException>(first.ValidateNexDDD).Message);
        services = new ServiceCollection();
        services.AddNexDDD().AddIdempotencyPolicy<PostPayment, PaymentPolicy>();
        using var second = services.BuildServiceProvider(true);
        Assert.Contains(nameof(IIdempotencyStore), Assert.Throws<InvalidOperationException>(second.ValidateNexDDD).Message);
    }

    /// <summary>代表已声明命令锁策略但宿主尚未配置锁组件的情况。</summary>
    private sealed class Policy : ICommandLockPolicy<PostPayment>
    {
        /// <summary>用支付号构造受保护资源，供注册校验检查锁组件。</summary>
        public LockRule Describe(PostPayment command) => new("account", command.PaymentNo, TimeSpan.FromSeconds(5));
    }
}
