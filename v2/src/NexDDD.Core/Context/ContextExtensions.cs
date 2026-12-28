using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;

namespace NexDDD.Context;

/// <summary>登记只读上下文，并按需启用租户策略、连接选择和幂等分区。</summary>
public static class ContextExtensions
{
    /// <summary>注册宿主独立的异步上下文，并将身份、租户和追踪只读接口映射到同一实例。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    internal static void AddContext(IServiceCollection services)
    {
        services.TryAddSingleton<OperationContext>();
        services.TryAddSingleton<ICurrentContext>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentUser>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTrace>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTenant>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<IActorScope>(sp => sp.GetRequiredService<OperationContext>());
    }

    /// <summary>登记租户授权、范围管理和连接查找；只允许启用一次，以保持策略和连接配置一致。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="lookup">根据已验证租户范围和逻辑数据源查找连接的委托，缺失时返回空值。</param>
    /// <typeparam name="TAccess">宿主提供的租户访问授权策略类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddMultiTenancy<TAccess>(this INexDddBuilder builder,
        Func<TenantScope, string, string?> lookup) where TAccess : class, ITenantAccess
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (builder.Services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(ITenantScope)))
            throw new InvalidOperationException("请仅调用一次 AddMultiTenancy，避免租户权限和连接解析配置不一致。");
        builder.Services.AddScoped<ITenantAccess, TAccess>();
        builder.Services.AddScoped<ITenantScope, TenantManager>();
        builder.Services.AddSingleton<IOperationScope>(sp => sp.GetRequiredService<OperationContext>());
        builder.Services.TryAddScoped<IConnectionStringResolver>(sp =>
            new Connections(sp.GetRequiredService<ICurrentTenant>(), lookup));
        return builder;
    }

    /// <summary>在每次解析时检查目标，缺失独库配置时拒绝回退到共库。</summary>
    /// <param name="current">当前可信身份及租户范围的只读视图。</param>
    /// <param name="lookup">根据已验证租户范围和逻辑数据源查找连接的委托，缺失时返回空值。</param>
    private sealed class Connections(ICurrentTenant current, Func<TenantScope, string, string?> lookup) : IConnectionStringResolver
    {
        /// <summary>按当前已验证租户查找逻辑数据源，未解析范围或缺失连接时拒绝回退。</summary>
        /// <param name="source">需要在当前授权范围内查找的逻辑数据源名称。</param>
        /// <returns>当前已验证范围对应的连接配置，不会回退到其他租户。</returns>
        public string Resolve(string source)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            if (current.Tenant.Kind == TenantKind.Unresolved)
                throw new UnauthorizedAccessException("禁止为未解析范围获取连接。");
            var connection = lookup(current.Tenant, source);
            return !string.IsNullOrWhiteSpace(connection) ? connection : throw new InvalidOperationException("未配置目标数据源。");
        }
    }
}
