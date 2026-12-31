using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Identity;
using NexDDD.Validation;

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
    /// <summary>为控制台或后台服务注册核心能力和输入验证，只发现标记类型所在程序集的命令、查询与领域事件处理器。</summary>
    /// <typeparam name="TMarker">业务处理器所在程序集的任意类型。其他程序集使用 AddHandlersFrom 显式追加。</typeparam>
    /// <param name="services">宿主服务集合。重复登记处理器或验证行为时立即报告冲突。</param>
    /// <returns>同一集合的构建器，可继续添加仓储和事务支持。宿主构建后调用 ValidateNexDDD 检查依赖。</returns>
    public static INexDddBuilder AddNexDDD<TMarker>(this IServiceCollection services) =>
        services.AddNexDDD().AddValidation().AddHandlersFrom(typeof(TMarker).Assembly);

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
