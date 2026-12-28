using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;

namespace NexDDD.Caching;

/// <summary>把本机缓存和业务授权策略接入已有应用，缓存包以外的应用不加载缓存实现。</summary>
public static class CachingExtensions
{
    /// <summary>按作用域注册授权策略与类型缓存。已注册默认授权策略时拒绝覆盖，不自动启用分布式缓存。</summary>
    /// <typeparam name="TAccess">每次读取前按当前身份计算权限范围和版本的业务实现。</typeparam>
    /// <param name="builder">当前应用的服务注册入口。</param>
    /// <returns>原注册入口，供继续选择其他模块。</returns>
    public static INexDddBuilder AddMemoryCaching<TAccess>(this INexDddBuilder builder)
        where TAccess : class, ICacheAccess
    {
        builder.AddProvider<ICacheAccess, TAccess>();
        builder.Services.AddMemoryCache();
        builder.Services.TryAddScoped<ScopedCache>();
        return builder;
    }
}
