using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Identity;

namespace NexDDD.DependencyInjection;

/// <summary>向扩展包开放当前宿主的注册集合，无需访问全局容器。</summary>
public interface INexDddBuilder
{
    /// <summary>当前宿主的服务登记集合，扩展包应在此登记而非访问全局容器。</summary>
    IServiceCollection Services { get; }
}

/// <summary>为每个宿主注册可替换的时间与标识服务。</summary>
public static class NexDddServiceCollectionExtensions
{
    /// <summary>建立统一注册入口，提供可替换的时间、上下文、调度和默认 Guid 生成器，供后续链式扩展。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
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
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    private sealed class Builder(IServiceCollection services) : INexDddBuilder
    {
        /// <summary>本次链式注册共享的服务集合，不持有构建后的服务实例。</summary>
        public IServiceCollection Services { get; } = services;
    }
}
