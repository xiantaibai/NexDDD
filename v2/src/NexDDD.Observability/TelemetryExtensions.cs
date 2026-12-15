using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Diagnostics;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace NexDDD.Observability;

/// <summary>显式订阅框架自有追踪及指标，不启动网络导出或覆盖宿主采样配置。</summary>
public static class TelemetryExtensions
{
    public static INexDddBuilder AddNexDddTelemetry(this INexDddBuilder builder)
    {
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource(NexDiagnostics.Name))
            .WithMetrics(metrics => metrics.AddMeter(NexDiagnostics.Name));
        return builder;
    }
}
