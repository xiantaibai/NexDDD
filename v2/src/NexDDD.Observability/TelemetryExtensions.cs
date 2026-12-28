using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Diagnostics;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace NexDDD.Observability;

/// <summary>显式订阅框架自有追踪及指标，不启动网络导出或覆盖宿主采样配置。</summary>
public static class TelemetryExtensions
{
    /// <summary>保留已有宿主使用的遥测注册名称，沿用相同的来源和指标配置。</summary>
    /// <param name="builder">应用的服务注册入口。</param>
    /// <returns>传入的注册入口。</returns>
    public static INexDddBuilder AddNexDddTelemetry(this INexDddBuilder builder) => builder.AddTelemetry();

    /// <summary>订阅框架追踪和指标，导出器及采样由宿主配置。</summary>
    /// <param name="builder">已注册核心服务的应用入口。</param>
    /// <returns>当前注册入口，可继续配置其他模块。</returns>
    public static INexDddBuilder AddTelemetry(this INexDddBuilder builder)
    {
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource(NexDiagnostics.Name))
            .WithMetrics(metrics => metrics.AddMeter(NexDiagnostics.Name));
        return builder;
    }
}
