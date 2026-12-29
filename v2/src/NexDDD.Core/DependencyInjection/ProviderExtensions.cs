using NexDDD.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.DependencyInjection;

/// <summary>由宿主在启动时核对组件能力，不打开数据库连接或创建临时容器。</summary>
public interface INexDddConfigurationCheck
{
    /// <summary>核对本组件必需的注册和能力，发现不匹配时抛出可定位的配置异常。</summary>
    void Validate();
}

/// <summary>把提供程序的名称和实现类型随服务一起登记，避免旧宿主观察到新宿主的配置。</summary>
/// <param name="Name">空值对应默认实现。</param>
/// <param name="Implementation">供启动检查读取声明特性的具体类型。</param>
/// <typeparam name="T">提供程序对外契约。</typeparam>
internal sealed record ProviderRegistration<T>(string? Name, Type Implementation);

/// <summary>使用当前容器区分默认与命名实现，未配置的显式名称不可回退。</summary>
public static class ProviderExtensions
{
    /// <summary>登记默认或命名提供程序及其生命周期，拒绝空名称、非法生命周期和同名重复实现。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="name">可选实现名称或契约名称，空引用表示默认实现的场景由当前入口约定。</param>
    /// <param name="lifetime">服务生命周期，默认使用操作作用域。</param>
    /// <typeparam name="TContract">提供程序对调用方公开的能力契约。</typeparam>
    /// <typeparam name="TImplementation">实现目标能力契约的具体服务类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddProvider<TContract, TImplementation>(this INexDddBuilder builder,
        string? name = null, ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TContract : class where TImplementation : class, TContract
    {
        ValidateName(name);
        if (!Enum.IsDefined(lifetime))
            throw new ArgumentOutOfRangeException(nameof(lifetime), "请使用 Singleton、Scoped 或 Transient 生命周期。");
        if (typeof(TImplementation).IsAbstract)
            throw new InvalidOperationException($"请为 {typeof(TContract)} 注册可实例化的实现类型。");
        if (builder.Services.Any(s => s.ServiceType == typeof(TContract) && Equals(s.ServiceKey, name)))
            throw NexDiagnostics.Failure("NEX1102", $"重复注册 {typeof(TContract)}，名称为 {name ?? "默认"}。请保留一个实现或指定不同名称。");

        builder.Services.AddSingleton(new ProviderRegistration<TContract>(name, typeof(TImplementation)));
        builder.Services.Add(name is null
            ? new ServiceDescriptor(typeof(TContract), typeof(TImplementation), lifetime)
            : new ServiceDescriptor(typeof(TContract), name, typeof(TImplementation), lifetime));
        return builder;
    }

    /// <summary>按名称精确解析提供程序；未配置的名称立即报错，不隐式回退到默认实现。</summary>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    /// <param name="name">可选实现名称或契约名称，空引用表示默认实现的场景由当前入口约定。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    /// <returns>精确匹配指定名称或默认注册的服务实例。</returns>
    public static T GetProvider<T>(this IServiceProvider services, string? name = null) where T : class
    {
        ValidateName(name);
        return (name is null ? services.GetService<T>() : services.GetKeyedService<T>(name)) ?? throw Missing<T>(name);
    }

    /// <summary>注册、声明依赖和解析采用同一名称规则，空白名称不能代替默认提供程序。</summary>
    /// <param name="name">空引用表示默认提供程序，命名提供程序必须传入非空白名称。</param>
    private static void ValidateName(string? name)
    {
        if (name != null && string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("命名实现需要非空名称。", nameof(name));
    }

    /// <summary>构造包含契约及实现名称的缺失配置异常，帮助宿主定位应补充的注册。</summary>
    /// <param name="name">可选实现名称或契约名称，空引用表示默认实现的场景由当前入口约定。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    /// <returns>包含缺失契约、实现名称及注册建议的配置异常。</returns>
    private static InvalidOperationException Missing<T>(string? name) =>
        NexDiagnostics.Failure("NEX1101", $"缺少 {typeof(T)} 的 {name ?? "默认"} 实现。请调用 AddProvider 或对应模块注册扩展，并核对名称。");

    /// <summary>登记能力存在性检查，供允许按请求选择命名实现的策略在启动时验证候选。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="registration">配置缺失时展示给宿主的建议注册入口。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    internal static INexDddBuilder RequireAnyProvider<T>(this INexDddBuilder builder, string registration)
    {
        builder.Services.AddSingleton<INexDddConfigurationCheck>(sp => new Capability<T>(
            sp.GetRequiredService<IServiceProviderIsKeyedService>(), sp.GetServices<ProviderRegistration<T>>(),
            sp.GetRequiredService<RegistrationCatalog>(), registration));
        return builder;
    }

    /// <summary>策略允许按请求选择命名实现，启动阶段只要求存在至少一个候选。</summary>
    /// <param name="catalog">当前容器的可用服务目录。</param>
    /// <param name="hints">宿主通过原生容器登记的命名服务目录。</param>
    /// <param name="entries">随当前容器固定下来的命名候选。</param>
    /// <param name="registration">配置缺失时展示给宿主的建议注册入口。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    private sealed class Capability<T>(IServiceProviderIsKeyedService catalog, IEnumerable<ProviderRegistration<T>> entries,
        RegistrationCatalog hints, string registration) : INexDddConfigurationCheck
    {
        /// <summary>检查服务集合中至少存在一个目标契约的实现，缺失时提示对应注册入口。</summary>
        public void Validate()
        {
            if (!catalog.IsService(typeof(T)) && !hints.HasNamed(typeof(T)) &&
                !entries.Any(e => e.Name != null && catalog.IsKeyedService(typeof(T), e.Name)))
                throw NexDiagnostics.Failure("NEX1101", $"缺少 {typeof(T)}，请先配置 {registration}。");
        }
    }

    /// <summary>登记指定默认或命名提供程序的启动检查，检查过程不创建其基础设施实例。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="name">可选实现名称或契约名称，空引用表示默认实现的场景由当前入口约定。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder RequireProvider<T>(this INexDddBuilder builder, string? name = null) where T : class
    {
        ValidateName(name);
        builder.Services.AddScoped<INexDddConfigurationCheck>(sp => new RequiredProvider<T>(sp, name));
        return builder;
    }

    /// <summary>在临时服务作用域内核对管线顺序并执行组件检查，结束后释放检查服务。</summary>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    public static void ValidateNexDDD(this IServiceProvider services) => services.ValidateNexDDD(null);

    /// <summary>校验当前宿主，发现可选的输入验证遗漏时通知开发者；配置错误仍直接抛出。</summary>
    /// <param name="services">已构建的应用容器，检查期间创建独立作用域。</param>
    /// <param name="warning">接收启动提醒的回调，空值时跳过可选的注解扫描。</param>
    public static void ValidateNexDDD(this IServiceProvider services, Action<string>? warning)
    {
        using var scope = services.CreateScope();
        DispatchExtensions.ValidatePipeline(scope.ServiceProvider, warning);
        foreach (var check in scope.ServiceProvider.GetServices<INexDddConfigurationCheck>())
            check.Validate();
    }

    /// <summary>仅检查依赖是否已登记，资源访问由请求作用域处理。</summary>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    /// <param name="name">可选实现名称或契约名称，空引用表示默认实现的场景由当前入口约定。</param>
    /// <typeparam name="T">需要登记、检查或解析的能力契约类型。</typeparam>
    private sealed class RequiredProvider<T>(IServiceProvider services, string? name) : INexDddConfigurationCheck
    {
        /// <summary>通过服务目录核对指定名称是否已经登记，避免为配置检查访问数据库等外部资源。</summary>
        public void Validate()
        {
            var catalog = services.GetRequiredService<IServiceProviderIsKeyedService>();
            var configured = name is null ? catalog.IsService(typeof(T)) : catalog.IsKeyedService(typeof(T), name);
            if (!configured)
                throw Missing<T>(name);
        }
    }
}
