using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;

namespace NexDDD.Core.Tests;

/// <summary>验证宿主之间、不同作用域和具名实现之间的配置边界。</summary>
public sealed class ProviderTests
{
    /// <summary>检查命名实现按作用域复用，并在所属作用域结束时释放。</summary>
    [Fact]
    public void NamedProvidersRespectTheirScopeAndDisposeWithIt()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD().AddProvider<IIdGenerator<long>, Counter>("first")
            .AddProvider<IIdGenerator<long>, Counter>().RequireProvider<IIdGenerator<long>>("first");
        Assert.Throws<InvalidOperationException>(() => builder.AddProvider<IIdGenerator<long>, Counter>("first"));
        Assert.Throws<InvalidOperationException>(() => builder.AddProvider<IIdGenerator<long>, Counter>());
        using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        Counter instance;
        using (var scope = host.CreateScope())
        {
            var sp = scope.ServiceProvider;
            instance = Assert.IsType<Counter>(sp.GetProvider<IIdGenerator<long>>("first"));
            Assert.Same(instance, sp.GetProvider<IIdGenerator<long>>("first"));
            Assert.NotSame(instance, sp.GetProvider<IIdGenerator<long>>());
            Assert.Throws<InvalidOperationException>(() => sp.GetProvider<IIdGenerator<long>>("unknown"));
        }
        Assert.True(instance.Disposed);
        using var other = host.CreateScope();
        Assert.NotSame(instance, other.ServiceProvider.GetProvider<IIdGenerator<long>>("first"));
    }

    /// <summary>核对非法生命周期、空白名称及缺失实现均提供可定位的异常。</summary>
    [Fact]
    public void RejectInvalidLifetimeAndExplainMissingNames()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddProvider<IIdGenerator<long>, Counter>(lifetime: (ServiceLifetime)99));
        Assert.Throws<ArgumentException>(() => builder.AddProvider<IIdGenerator<long>, Counter>(" "));
        Assert.Throws<ArgumentException>(() => builder.RequireProvider<IIdGenerator<long>>(" "));
        using var invalid = services.BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => invalid.GetProvider<IIdGenerator<long>>(" "));
        builder.AddProvider<IIdGenerator<long>, Counter>();
        using var host = services.BuildServiceProvider(true);
        var error = Assert.Throws<InvalidOperationException>(() => host.GetProvider<IIdGenerator<long>>("region"));
        Assert.Contains("region", error.Message);
        Assert.Contains("AddProvider", error.Message);
    }

    /// <summary>在两个宿主中验证同名实现的要求不会跨容器传播。</summary>
    [Fact]
    public void MissingRequirementDoesNotLeakAcrossHosts()
    {
        var first = new ServiceCollection();
        first.AddNexDDD().RequireProvider<IIdGenerator<long>>();
        using var missing = first.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(missing.ValidateNexDDD);
        var second = new ServiceCollection();
        second.AddNexDDD();
        using var empty = second.BuildServiceProvider();
        empty.ValidateNexDDD();
    }

    /// <summary>记录测试服务是否随作用域释放。</summary>
    private sealed class Counter : IIdGenerator<long>, IDisposable
    {
        /// <summary>记录实现是否已随作用域释放。</summary>
        public bool Disposed { get; private set; }
        /// <summary>标记容器已释放本计数器。</summary>
        public void Dispose() => Disposed = true;
        /// <summary>返回固定测试标识以隔离作用域行为。</summary>
        public ValueTask<long> NextAsync(CancellationToken ct = default) => ValueTask.FromResult(1L);
    }
}
