using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NexDDD.Diagnostics;

/// <summary>集中维护诊断源和低基数度量，标识、请求和业务载荷不作为指标维度。</summary>
public static class NexDiagnostics
{
    public const string Name = "NexDDD";
    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Count = Meter.CreateCounter<long>("nexddd.operations");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("nexddd.duration", "ms");

    /// <summary>每次调度都检查当前监听状态，使运行期间新加入的追踪或指标监听器立即生效。</summary>
    internal static bool IsEnabled => Source.HasListeners() || Count.Enabled || Latency.Enabled;

    public static Measurement Begin(string stage, ActivityKind kind = ActivityKind.Internal, string? parent = null) =>
        new(stage, parent is null ? Source.StartActivity(stage, kind) : Source.StartActivity(stage, kind, parent));

    /// <summary>度量一个操作阶段，只记录固定阶段和结果，异常信息由宿主另行处理。</summary>
    public sealed class Measurement : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly string _stage;
        private readonly Activity? _activity;
        private string _result = "error";
        internal Measurement(string stage, Activity? activity) => (_stage, _activity) = (stage, activity);
        public void Succeed() => _result = "success";
        public void Unknown() => _result = "unknown";
        public void Dispose()
        {
            _activity?.SetTag("nexddd.result", _result);
            _activity?.SetStatus(_result == "success" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            _activity?.Dispose();
            TagList tags = new() { { "stage", _stage }, { "result", _result } };
            Count.Add(1, tags);
            Latency.Record(Stopwatch.GetElapsedTime(_start).TotalMilliseconds, tags);
        }
    }
}
