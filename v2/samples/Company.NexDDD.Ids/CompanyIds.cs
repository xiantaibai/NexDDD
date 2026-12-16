using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

/// <summary>以运行时的时间有序标识替换默认随机标识，不依赖框架内部实现。</summary>
public sealed class CompanyGuidGenerator : IIdGenerator<Guid>
{
    public ValueTask<Guid> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Guid.CreateVersion7());
    }
}

/// <summary>只使用公开的注册契约声明独立生成器和生命周期。</summary>
public static class CompanyIdExtensions
{
    /// <summary>显式替换默认生成器，其他名称的实现继续由原注册负责。</summary>
    public static INexDddBuilder UseCompanyGuids(this INexDddBuilder builder)
    {
        builder.Services.Replace(ServiceDescriptor.Singleton<IIdGenerator<Guid>, CompanyGuidGenerator>());
        return builder;
    }

    public static INexDddBuilder AddCompanyIds(this INexDddBuilder builder, string? name = null) =>
        builder.AddProvider<IIdGenerator<long>, CompanyIds>(name, ServiceLifetime.Singleton);
}
