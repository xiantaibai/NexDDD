using System.Diagnostics;
using System.Diagnostics.Metrics;
using NexDDD.Idempotency;
using NexDDD.Integration;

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
    private static readonly Counter<long> Decisions = Meter.CreateCounter<long>("nexddd.decisions");
    private static readonly Histogram<double> QueueWait = Meter.CreateHistogram<double>("nexddd.queue.wait", "ms");
    private static readonly Histogram<double> QueueHold = Meter.CreateHistogram<double>("nexddd.queue.hold", "ms");
    private static long _failures;
    // 拉取时读取累计值，避免在监听器抛错的线程上递归发布另一条指标。
    private static readonly ObservableCounter<long> Failures = Meter.CreateObservableCounter(
        "nexddd.diagnostics.failures", static () => Interlocked.Read(ref _failures));

    /// <summary>仅在订阅等待耗时时取单调时钟，关闭诊断时不创建队列度量对象。</summary>
    internal static long QueueStart => QueueWait.Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>只在宿主订阅持有时长时读取许可取得时刻，不记录业务键。</summary>
    internal static long HoldStart => QueueHold.Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>释放资源许可后才调用宿主回调，不延长下一位等待者的排队时间。</summary>
    /// <param name="start">取得许可的时刻，零表示未订阅。超时、队满及排队取消不产生样本。</param>
    /// <param name="end">归还许可前的单调时钟值，排除注销队列条目和诊断回调的时间。</param>
    internal static void HoldFinished(long start, long end)
    {
        if (start == 0 || !QueueHold.Enabled) return;
        try { QueueHold.Record(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds); }
        catch (Exception) { Interlocked.Increment(ref _failures); }
    }

    /// <summary>以受控常量记录框架决策，不接收请求标识、业务错误码和异常载荷。</summary>
    /// <param name="stage">决定执行分支的固定阶段。</param>
    /// <param name="result">该阶段定义的有限结果集合之一。</param>
    internal static void Decision(string stage, string result)
    {
        if (!Decisions.Enabled) return;
        try { Decisions.Add(1, new("stage", stage), new("result", result)); }
        catch (Exception) { Interlocked.Increment(ref _failures); }
    }

    /// <summary>在资源等待结束时独立计量，不把处理器、锁和事务时间计入排队耗时。</summary>
    /// <param name="start">等待开始时的单调时钟值，未启用时为零。</param>
    /// <param name="result">取得许可、排队取消、等待超时或容量已满。</param>
    internal static void QueueFinished(long start, string result)
    {
        var elapsed = start == 0 ? 0 : Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Decision("command.queue", result);
        if (start == 0 || !QueueWait.Enabled) return;
        try { QueueWait.Record(elapsed, new KeyValuePair<string, object?>("result", result)); }
        catch (Exception) { Interlocked.Increment(ref _failures); }
    }

    /// <summary>只记录幂等存储作出的判断，未知枚举值也不扩展标签集合。</summary>
    /// <param name="stage">命令或消息的独立占位阶段。</param>
    /// <param name="status">本次申请返回的状态，不等于整笔事务结果。</param>
    internal static void Claim(string stage, ClaimStatus status) => Decision(stage, status switch
    {
        ClaimStatus.Acquired => "acquired",
        ClaimStatus.Processing => "processing",
        ClaimStatus.Completed => "completed",
        ClaimStatus.Conflict => "conflict",
        ClaimStatus.LostOwnership => "lost_ownership",
        _ => "uncertain"
    });

    /// <summary>只在消费最终返回时计数，区分正常成功、重复、可重投、永久错误和待核实。</summary>
    /// <param name="result">实际交给消息适配器的最终分类。</param>
    internal static void Consumed(ConsumptionResult result) => Decision("message.consume", result switch
    {
        ConsumptionResult.Success => "success",
        ConsumptionResult.AlreadyProcessed => "duplicate",
        ConsumptionResult.PermanentFailure => "permanent",
        ConsumptionResult.RetryableFailure => "retryable",
        _ => "unknown"
    });

    /// <summary>每次调度都检查当前监听状态，使运行期间新加入的追踪或指标监听器立即生效。</summary>
    internal static bool IsEnabled => Source.HasListeners() || Count.Enabled || Latency.Enabled;

    /// <summary>活动回调中断后恢复原调用链。切换当前活动本身也会触发宿主通知，二次失败只计数。</summary>
    /// <param name="previous">进入框架前的当前活动，没有上层链路时为空。</param>
    private static void Restore(Activity? previous)
    {
        if (Activity.Current == previous) return;
        try { Activity.Current = previous; }
        catch (Exception) { Interlocked.Increment(ref _failures); }
    }

    /// <summary>开始一个操作阶段的追踪与计时，可沿用显式父链路；即使没有追踪监听器也能记录度量。</summary>
    /// <param name="stage">固定且低基数的诊断阶段名称，不能使用请求或业务标识。</param>
    /// <param name="kind">追踪活动的类别，默认表示进程内操作，消息可选择生产或消费类别。</param>
    /// <param name="parent">可选父追踪活动标识，空值时沿用当前链路。</param>
    /// <returns>需要在操作结束时释放的度量句柄，默认结果为失败。</returns>
    public static Measurement Begin(string stage, ActivityKind kind = ActivityKind.Internal, string? parent = null)
    {
        if (!Source.HasListeners()) return new(stage, null, null);
        var previous = Activity.Current;
        try
        {
            var activity = parent is null ? Source.StartActivity(stage, kind) : Source.StartActivity(stage, kind, parent);
            return new(stage, activity, previous);
        }
        catch (Exception)
        {
            // 监听器可能在活动已经成为当前活动后抛错，不能让失败的子链路污染业务调用。
            Interlocked.Increment(ref _failures);
            Restore(previous);
            return new(stage, null, null);
        }
    }

    /// <summary>度量一个操作阶段，只记录固定阶段和结果，异常信息由宿主另行处理。</summary>
    public sealed class Measurement : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly string _stage;
        private readonly Activity? _activity;
        private readonly Activity? _previous;
        private int _disposed;
        private string _result = "error";

        /// <summary>仅记录未订阅的本地事件类型，不读取或序列化事件数据。</summary>
        /// <param name="item">当前待分发的事件类型。</param>
        internal void DescribeEvent(Type item) => _activity?.SetTag("nexddd.event", item.FullName);
        /// <summary>保存阶段和可选追踪活动，默认按失败记录，调用方须显式标记成功或未知结果。</summary>
        /// <param name="stage">固定且低基数的诊断阶段名称，不能使用请求或业务标识。</param>
        /// <param name="activity">可选的追踪活动，没有监听器时可为空。</param>
        /// <param name="previous">当前执行流在启动前持有的活动，供停止监听器异常时恢复。</param>
        internal Measurement(string stage, Activity? activity, Activity? previous) =>
            (_stage, _activity, _previous) = (stage, activity, previous);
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
        /// <summary>只结算一次。各诊断通道的监听失败相互隔离，不能覆盖业务异常或改变提交结论。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var elapsed = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            if (_activity != null)
            {
                try
                {
                    _activity.SetTag("nexddd.result", _result);
                    _activity.SetStatus(_result == "success" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
                    _activity.Dispose();
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _failures);
                    if (Activity.Current == _activity) Restore(_previous);
                }
            }
            TagList tags = new() { { "stage", _stage }, { "result", _result } };
            try { Count.Add(1, tags); }
            catch (Exception) { Interlocked.Increment(ref _failures); }
            try { Latency.Record(elapsed, tags); }
            catch (Exception) { Interlocked.Increment(ref _failures); }
        }
    }
}
