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
    private readonly MeterListener _listener = new();
    internal Telemetry()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == NexDiagnostics.Name) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags) _tags.Enqueue(tag);
        });
        _listener.Start();
    }

    public override ExportResult Export(in Batch<Activity> batch)
    {
        foreach (var item in batch) _captured.Enqueue(item);
        return ExportResult.Success;
    }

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
            Assert.Contains(pair.Value?.ToString(), new[] { "command", "query", "cap.register", "db.commit",
                "message.publish", "message.consume", "success", "unknown", "error" });
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _listener.Dispose();
        base.Dispose(disposing);
    }
}
