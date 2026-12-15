using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Identity;

namespace NexDDD.DependencyInjection;

/// <summary>向扩展包开放当前宿主的注册集合，无需访问全局容器。</summary>
public interface INexDddBuilder
{
    IServiceCollection Services { get; }
}

/// <summary>为每个宿主注册可替换的时间与标识服务。</summary>
public static class NexDddServiceCollectionExtensions
{
    public static INexDddBuilder AddNexDDD(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        Context.ContextExtensions.AddContext(services);
        DispatchExtensions.AddDispatching(services);
        services.TryAddSingleton<IIdGenerator<Guid>, GuidGenerator>();
        return new Builder(services);
    }

    /// <summary>仅持有本次注册的服务集合，供后续链式扩展使用。</summary>
    private sealed class Builder(IServiceCollection services) : INexDddBuilder
    {
        public IServiceCollection Services { get; } = services;
    }
}
