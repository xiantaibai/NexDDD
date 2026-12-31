using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using NexDDD.Diagnostics;
using OpenTelemetry;

namespace NexDDD.Messaging.Tests;

/// <summary>使用进程内导出器观察实际链路，拒绝业务数据、原始异常或标识成为指标维度。</summary>
internal sealed class Telemetry : BaseExporter<Activity>
{
    private readonly ConcurrentQueue<Activity> _captured = new();
    private readonly ConcurrentQueue<KeyValuePair<string, object?>> _tags = new();
    private readonly ConcurrentQueue<KeyValuePair<string, object?>[]> _decisions = new();
    private readonly MeterListener _listener = new();

    /// <summary>在消息宿主开始工作前订阅指标，分别检查原有阶段与新增决策各自的标签约束。</summary>
    internal Telemetry()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == NexDiagnostics.Name) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "nexddd.decisions")
            {
                _decisions.Enqueue(tags.ToArray());
                return;
            }
            foreach (var tag in tags) _tags.Enqueue(tag);
        });
        _listener.Start();
    }

    /// <summary>在本机保留本次测试生成的活动，供调用方核对跨消息链路。</summary>
    /// <param name="batch">追踪处理器推送的一批已完成活动。</param>
    /// <returns>活动入队后返回成功，不访问外部采集器。</returns>
    public override ExportResult Export(in Batch<Activity> batch)
    {
        foreach (var item in batch) _captured.Enqueue(item);
        return ExportResult.Success;
    }

    /// <summary>核对同一链路的阶段、完成状态与允许上报的固定指标分类。</summary>
    /// <param name="traceParent">消息携带的父追踪标识，缺失或无效时断言失败。</param>
    /// <param name="stages">应成功结束的追踪阶段。</param>
    internal void AssertTrace(string? traceParent, params string[] stages)
    {
        Assert.True(ActivityContext.TryParse(traceParent, null, out var parent));
        var trace = _captured.Where(x => x.TraceId == parent.TraceId).ToArray();
        foreach (var stage in stages)
            Assert.Contains(trace, x => x.OperationName == stage && x.Status == ActivityStatusCode.Ok);
        Assert.All(trace.SelectMany(x => x.TagObjects), pair => Assert.Equal("nexddd.result", pair.Key));
        Assert.NotEmpty(_tags);
        Assert.All(_tags, pair =>
        {
            Assert.True(pair.Key is "stage" or "result");
            Assert.Contains(pair.Value?.ToString(), new[] { "command", "query", "cap.register", "cap.flush", "db.commit",
                "message.publish", "message.consume", "success", "unknown", "error" });
        });
        var samples = _decisions.Select(tags =>
        {
            Assert.Equal(2, tags.Length);
            var stage = Assert.IsType<string>(tags.Single(t => t.Key == "stage").Value);
            var result = Assert.IsType<string>(tags.Single(t => t.Key == "result").Value);
            Assert.True(stage switch
            {
                "command.claim" or "message.claim" => result is "acquired" or "processing" or "completed" or
                    "conflict" or "uncertain" or "lost_ownership",
                "command.queue" => result is "acquired" or "cancelled" or "busy" or "timeout",
                "message.consume" => result is "success" or "duplicate" or "retryable" or "permanent" or "unknown",
                "command.retry" => result is "scheduled" or "exhausted" or "unverified",
                _ => false
            });
            return (stage, result);
        }).ToArray();
        if (stages.Contains("cap.register"))
        {
            Assert.Contains(("command.claim", "acquired"), samples);
            Assert.Contains(("command.queue", "acquired"), samples);
        }
        if (stages.Contains("message.consume"))
        {
            Assert.Contains(("message.claim", "acquired"), samples);
            Assert.Contains(("message.consume", "success"), samples);
            Assert.Contains(("message.consume", "duplicate"), samples);
        }
    }

    /// <summary>随导出器注销度量监听，防止其他宿主的调用进入已结束的测试。</summary>
    /// <param name="disposing">主动释放时同时关闭托管监听器。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _listener.Dispose();
        base.Dispose(disposing);
    }
}
