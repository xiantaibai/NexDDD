using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.DependencyInjection;

/// <summary>由宿主在启动时核对组件能力，不打开数据库连接或创建临时容器。</summary>
public interface INexDddConfigurationCheck
{
    void Validate();
}

/// <summary>使用当前容器区分默认与命名实现，未配置的显式名称不可回退。</summary>
public static class ProviderExtensions
{
    public static INexDddBuilder AddProvider<TContract, TImplementation>(this INexDddBuilder builder,
        string? name = null, ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TContract : class where TImplementation : class, TContract
    {
        if (name != null && string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("命名实现需要非空名称。", nameof(name));
        if (!Enum.IsDefined(lifetime))
            throw new ArgumentOutOfRangeException(nameof(lifetime), "请使用 Singleton、Scoped 或 Transient 生命周期。");
        if (typeof(TImplementation).IsAbstract)
            throw new InvalidOperationException($"请为 {typeof(TContract)} 注册可实例化的实现类型。");
        if (builder.Services.Any(s => s.ServiceType == typeof(TContract) && Equals(s.ServiceKey, name)))
            throw new InvalidOperationException($"重复注册 {typeof(TContract)}，名称为 {name ?? "默认"}。");

        builder.Services.Add(name is null
            ? new ServiceDescriptor(typeof(TContract), typeof(TImplementation), lifetime)
            : new ServiceDescriptor(typeof(TContract), name, typeof(TImplementation), lifetime));
        return builder;
    }

    public static T GetProvider<T>(this IServiceProvider services, string? name = null) where T : class =>
        (name is null ? services.GetService<T>() : services.GetKeyedService<T>(name)) ??
        throw Missing<T>(name);

    private static InvalidOperationException Missing<T>(string? name) =>
        new($"缺少 {typeof(T)} 的 {name ?? "默认"} 实现。请调用 AddProvider 或对应模块注册扩展，并核对名称。");

    internal static INexDddBuilder RequireAnyProvider<T>(this INexDddBuilder builder, string registration)
    {
        builder.Services.AddSingleton<INexDddConfigurationCheck>(new Capability<T>(builder.Services, registration));
        return builder;
    }

    /// <summary>策略允许按请求选择命名实现，启动阶段只要求存在至少一个候选。</summary>
    private sealed class Capability<T>(IServiceCollection services, string registration) : INexDddConfigurationCheck
    {
        public void Validate()
        {
            if (!services.Any(s => s.ServiceType == typeof(T)))
                throw new InvalidOperationException($"缺少 {typeof(T)}，请先配置 {registration}。");
        }
    }

    public static INexDddBuilder RequireProvider<T>(this INexDddBuilder builder, string? name = null) where T : class
    {
        builder.Services.AddScoped<INexDddConfigurationCheck>(sp => new RequiredProvider<T>(sp, name));
        return builder;
    }

    public static void ValidateNexDDD(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        DispatchExtensions.ValidatePipeline(scope.ServiceProvider);
        foreach (var check in scope.ServiceProvider.GetServices<INexDddConfigurationCheck>())
            check.Validate();
    }

    /// <summary>仅检查依赖是否已登记，资源访问由请求作用域处理。</summary>
    private sealed class RequiredProvider<T>(IServiceProvider services, string? name) : INexDddConfigurationCheck
    {
        public void Validate()
        {
            var catalog = services.GetRequiredService<IServiceProviderIsKeyedService>();
            var configured = name is null ? catalog.IsService(typeof(T)) : catalog.IsKeyedService(typeof(T), name);
            if (!configured)
                throw Missing<T>(name);
        }
    }
}
