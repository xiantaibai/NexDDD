using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NexDDD.Diagnostics;

/// <summary>集中维护诊断源和低基数度量，标识、请求和业务载荷不作为指标维度。</summary>
public static class NexDiagnostics
{
    /// <summary>追踪源与度量源共用的稳定名称，供宿主配置监听和导出。</summary>
    public const string Name = "NexDDD";
    /// <summary>为框架故障附上结构化诊断编号，保留原有异常类型和可直接阅读的修复提示。</summary>
    /// <param name="code">受控的框架编号，独立于本地化消息。</param>
    /// <param name="detail">仅供开发者定位问题的中文说明。</param>
    /// <param name="cause">引发故障的底层异常，可省略。</param>
    /// <returns>交给调用者抛出的异常，公开响应不得包含内部说明。</returns>
    internal static InvalidOperationException Failure(string code, string detail, Exception? cause = null) =>
        new($"{code} {detail}", cause) { Data = { ["NexDDD.Code"] = code } };

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Count = Meter.CreateCounter<long>("nexddd.operations");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("nexddd.duration", "ms");

    /// <summary>每次调度都检查当前监听状态，使运行期间新加入的追踪或指标监听器立即生效。</summary>
    internal static bool IsEnabled => Source.HasListeners() || Count.Enabled || Latency.Enabled;

    /// <summary>开始一个操作阶段的追踪与计时，可沿用显式父链路；即使没有追踪监听器也能记录度量。</summary>
    /// <param name="stage">固定且低基数的诊断阶段名称，不能使用请求或业务标识。</param>
    /// <param name="kind">追踪活动的类别，默认表示进程内操作，消息可选择生产或消费类别。</param>
    /// <param name="parent">可选父追踪活动标识，空值时沿用当前链路。</param>
    /// <returns>需要在操作结束时释放的度量句柄，默认结果为失败。</returns>
    public static Measurement Begin(string stage, ActivityKind kind = ActivityKind.Internal, string? parent = null) =>
        new(stage, parent is null ? Source.StartActivity(stage, kind) : Source.StartActivity(stage, kind, parent));

    /// <summary>度量一个操作阶段，只记录固定阶段和结果，异常信息由宿主另行处理。</summary>
    public sealed class Measurement : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly string _stage;
        private readonly Activity? _activity;
        private string _result = "error";

        /// <summary>仅记录未订阅的本地事件类型，不读取或序列化事件数据。</summary>
        /// <param name="item">当前待分发的事件类型。</param>
        internal void DescribeEvent(Type item) => _activity?.SetTag("nexddd.event", item.FullName);
        /// <summary>保存阶段和可选追踪活动，默认按失败记录，调用方须显式标记成功或未知结果。</summary>
        /// <param name="stage">固定且低基数的诊断阶段名称，不能使用请求或业务标识。</param>
        /// <param name="activity">可选的追踪活动，没有监听器时可为空。</param>
        internal Measurement(string stage, Activity? activity) => (_stage, _activity) = (stage, activity);
        /// <summary>只给当前订阅者的活动写入类型名，不污染上层活动或度量标签。</summary>
        /// <param name="root">触发分发的根命令，独立事件可为空。</param>
        /// <param name="item">当前事件的实际类型。</param>
        /// <param name="handler">订阅者实现类型。</param>
        internal void DescribeHandler(Type? root, Type item, Type handler)
        {
            _activity?.SetTag("nexddd.command", root?.FullName);
            _activity?.SetTag("nexddd.event", item.FullName);
            _activity?.SetTag("nexddd.handler", handler.FullName);
        }

        /// <summary>将当前阶段标记为成功，实际计数和耗时在释放时写入。</summary>
        public void Succeed() => _result = "success";
        /// <summary>标记结果尚未核实，供提交结果未知等情况与普通失败区分。</summary>
        public void Unknown() => _result = "unknown";
        /// <summary>结束追踪活动并记录阶段、结果及毫秒耗时；调用方应通过作用域确保仅释放一次。</summary>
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
