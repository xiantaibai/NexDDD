using System.Reflection;
using DotNetCore.CAP;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Integration;

namespace NexDDD.Provider.Cap;

/// <summary>只检查宿主明确指定的 CAP 桥接类型，独立发布端可以继续直接使用 CAP 特性。</summary>
public static class CapRoutes
{
    /// <summary>登记桥接类并在启动时双向校验本宿主的全部 NexDDD 消费入口和指定的 CAP 路由。</summary>
    public static INexDddBuilder AddCapRoutes<TRoutes>(this INexDddBuilder builder) where TRoutes : class, ICapSubscribe
    {
        var services = builder.Services;
        var type = typeof(TRoutes);
        if (type.IsAbstract || services.Any(d => !d.IsKeyedService && d.ImplementationInstance is Bridge b && b.Type == type))
            throw new InvalidOperationException($"CAP 桥接类 {type.Name} 不可实例化或已重复注册。");
        services.TryAddTransient<TRoutes>();
        services.AddSingleton(new Bridge(type));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INexDddConfigurationCheck, RouteCheck>());
        return builder;
    }

    /// <summary>保存显式启用一致性验证的桥接类，避免扫描其他程序集。</summary>
    private sealed record Bridge(Type Type);

    /// <summary>对比主题和消费组，允许多个版本和分散在不同类型中的订阅。</summary>
    private sealed class RouteCheck(IEnumerable<Bridge> bridges, IEnumerable<ConsumerRoute> subscriptions)
        : INexDddConfigurationCheck
    {
        public void Validate()
        {
            var missing = subscriptions.Select(r => (r.Group, r.Topic)).ToHashSet();
            var seen = new HashSet<(string, string)>();
            foreach (var bridge in bridges)
            {
                var count = 0;
                foreach (var method in bridge.Type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                foreach (var route in method.GetCustomAttributes<CapSubscribeAttribute>())
                {
                    count++;
                    var location = $"{bridge.Type.Name}.{method.Name} ({route.Group}, {route.Name})";
                    if (string.IsNullOrWhiteSpace(route.Group) || !method.GetParameters().Any(p => p.ParameterType == typeof(IntegrationEnvelope)))
                        throw new InvalidOperationException($"CAP 路由 {location} 需要明确消费组和 IntegrationEnvelope 入参。");
                    if (!seen.Add((route.Group, route.Name)))
                        throw new InvalidOperationException($"CAP 路由 {location} 重复，请保留一个桥接入口。");
                    if (!missing.Remove((route.Group, route.Name)))
                        throw new InvalidOperationException($"CAP 路由 {location} 缺少对应 AddConsumer，请核对消费组、事件名和版本。");
                }
                if (count == 0)
                    throw new InvalidOperationException($"{bridge.Type.Name} 缺少公开的 CapSubscribe 方法。");
            }
            if (missing.Count > 0)
                throw new InvalidOperationException($"缺少 CapSubscribe 路由，请补齐消费组和版本 {string.Join("、", missing)}。");
        }
    }
}
