using NexDDD.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.DependencyInjection;

/// <summary>通过容器注册目录预检处理器的直接依赖。实际实例及生命周期仍由请求作用域管理。</summary>
/// <param name="handler">已显式登记或扫描发现的处理器类型。</param>
/// <param name="catalog">查询默认和命名服务的目录，不执行工厂或打开数据库。</param>
internal sealed class HandlerCheck(Type handler, IServiceProviderIsKeyedService catalog) : INexDddConfigurationCheck
{
    /// <summary>至少一个公开构造函数应能匹配已登记服务和可选参数。全部不匹配时列出缺失的依赖类型。</summary>
    public void Validate()
    {
        var missing = new HashSet<string>();
        foreach (var constructor in handler.GetConstructors())
        {
            var valid = true;
            foreach (var parameter in constructor.GetParameters())
            {
                if (parameter.HasDefaultValue || parameter.IsDefined(typeof(ServiceKeyAttribute))) continue;
                var key = parameter.GetCustomAttribute<FromKeyedServicesAttribute>();
                var type = parameter.ParameterType;
                if (key?.Key is { } name ? catalog.IsKeyedService(type, name) : catalog.IsService(type)) continue;
                valid = false;
                missing.Add(key?.Key is null ? type.ToString() : $"{type}（名称 {key.Key}）");
            }
            if (valid) return;
        }
        var reason = missing.Count == 0 ? "缺少公开构造函数" : $"缺少依赖 {string.Join("、", missing)}";
        throw NexDiagnostics.Failure("NEX1003", $"处理器 {handler.FullName} {reason}。请检查构造函数、AddScoped 或 AddKeyedScoped 注册及对应模块配置。");
    }
}
