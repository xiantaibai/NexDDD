using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;

namespace Company.NexDDD.Ids;

/// <summary>演示在框架之外接入进程内递增标识，不适用于跨进程或持久化数据。</summary>
public sealed class CompanyIds : IIdGenerator<long>
{
    private long _last;

    public ValueTask<long> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Interlocked.Increment(ref _last));
    }
}

/// <summary>只使用公开的注册契约声明独立生成器和生命周期。</summary>
public static class CompanyIdExtensions
{
    public static INexDddBuilder AddCompanyIds(this INexDddBuilder builder, string? name = null) =>
        builder.AddProvider<IIdGenerator<long>, CompanyIds>(name, ServiceLifetime.Singleton);
}
