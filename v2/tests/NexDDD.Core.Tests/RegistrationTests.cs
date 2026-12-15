using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;

namespace NexDDD.Core.Tests;

/// <summary>验证核心默认服务可被替换且仅影响当前宿主。</summary>
public sealed class RegistrationTests
{
    [Fact]
    public async Task DefaultGuidGeneratorHonorsCancellationAndLongRequiresConfiguration()
    {
        var services = new ServiceCollection();
        services.AddNexDDD();
        services.AddNexDDD();
        using var host = services.BuildServiceProvider();
        var generator = Assert.Single(host.GetServices<IIdGenerator<Guid>>());
        Assert.NotEqual(Guid.Empty, await generator.NextAsync());
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await generator.NextAsync(new CancellationToken(true)));

        var error = Assert.Throws<InvalidOperationException>(() => host.GetRequiredService<IIdGenerator<long>>());
        Assert.Contains("IIdGenerator", error.Message);
        Assert.Contains("Int64", error.Message);
    }

    [Fact]
    public void UtcInstantAndBusinessDayAreIndependentOfHostTimeZone()
    {
        var first = new ServiceCollection();
        var instant = new DateTimeOffset(2026, 12, 15, 16, 5, 0, TimeSpan.Zero);
        first.AddSingleton<TimeProvider>(new FixedTime(instant));
        Assert.Same(first, first.AddNexDDD().Services);
        var second = new ServiceCollection();
        second.AddNexDDD();
        using var one = first.BuildServiceProvider();
        using var two = second.BuildServiceProvider();

        var utc = one.GetRequiredService<TimeProvider>().GetUtcNow();
        Assert.Equal(TimeSpan.Zero, utc.Offset);
        Assert.Equal(15, utc.Day);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        Assert.Equal(16, TimeZoneInfo.ConvertTime(utc, zone).Day);
        Assert.Same(TimeProvider.System, two.GetRequiredService<TimeProvider>());
    }

    /// <summary>固定到账时刻，使跨日验证不受执行日期影响。</summary>
    private sealed class FixedTime(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }
}
