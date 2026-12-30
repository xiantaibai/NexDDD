using System.Diagnostics;
using System.Diagnostics.Metrics;
using NexDDD.Diagnostics;

namespace NexDDD.Core.Tests;

/// <summary>故障注入会注册进程级监听器，独占测试进程以免影响其他测试的采样。</summary>
[CollectionDefinition(nameof(DiagnosticsCollection), DisableParallelization = true)]
public sealed class DiagnosticsCollection { }

/// <summary>用真实的运行时追踪和度量回调验证异常隔离、上下文恢复与计数的一致性。</summary>
[Collection(nameof(DiagnosticsCollection))]
public sealed class DiagnosticsTests
{
    /// <summary>分别在开始和停止活动时抛错，验证宿主原有父链路保留，业务异常对象也保持不变。</summary>
    /// <param name="atStart">为真时在活动开始时抛错，否则在停止时抛错。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FaultyActivityCallbackPreservesParentAndBusinessFailure(bool atStart)
    {
        using var parent = new Activity("parent").Start();
        var calls = 0;
        // 在活动已成为当前活动之后注入故障，覆盖恢复异步调用上下文的路径。
        void Fail(Activity activity)
        {
            if (activity.OperationName != "probe") return;
            calls++;
            throw new InvalidOperationException("模拟追踪监听器故障");
        }
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NexDiagnostics.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = atStart ? Fail : null,
            ActivityStopped = atStart ? null : Fail
        };
        ActivitySource.AddActivityListener(listener);
        var original = new ApplicationException("保留业务错误");
        // 用同步业务调用验证释放阶段的诊断故障不会覆盖原异常。
        void Work()
        {
            using var measurement = NexDiagnostics.Begin("probe");
            if (atStart) Assert.Same(parent, Activity.Current);
            throw original;
        }
        var observed = Assert.Throws<ApplicationException>(Work);
        Assert.Same(original, observed);
        Assert.Equal(1, calls);
        Assert.Same(parent, Activity.Current);
    }

    /// <summary>恢复父活动时宿主的活动切换通知也可能失败，业务线程仍应正常返回并保留原活动。</summary>
    [Fact]
    public void RestoringParentSurvivesASecondCallbackFailure()
    {
        using var parent = new Activity("parent").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NexDiagnostics.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = static _ => throw new InvalidOperationException("启动追踪失败")
        };
        ActivitySource.AddActivityListener(listener);
        var calls = 0;
        // 只在本次同步调用恢复父活动时注入第二次故障。
        void FailOnReturn(object? sender, ActivityChangedEventArgs change)
        {
            if (change.Current != parent || change.Previous?.OperationName != "probe") return;
            calls++;
            throw new InvalidOperationException("恢复通知失败");
        }
        Activity.CurrentChanged += FailOnReturn;
        try
        {
            using var measurement = NexDiagnostics.Begin("probe");
            measurement.Succeed();
        }
        finally { Activity.CurrentChanged -= FailOnReturn; }
        Assert.Equal(1, calls);
        Assert.Same(parent, Activity.Current);
    }

    /// <summary>计数或耗时监听失败时仍尝试另一个通道。重复释放不重复上报，故障累计值可由独立监听器拉取。</summary>
    [Fact]
    public void MetricFaultsDoNotReenterOrSuppressOtherMeasurements()
    {
        var measurement = NexDiagnostics.Begin("probe");
        long failures = -1;
        int counts = 0, durations = 0;
        string? result = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == NexDiagnostics.Name) owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "nexddd.diagnostics.failures") failures = value;
            if (instrument.Name != "nexddd.operations") return;
            counts++;
            throw new InvalidOperationException("模拟计数回调失败");
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name != "nexddd.duration") return;
            durations++;
            foreach (var tag in tags)
                if (tag.Key == "result") result = tag.Value as string;
            throw new InvalidOperationException("模拟耗时回调失败");
        });
        listener.Start();
        listener.RecordObservableInstruments();
        var before = failures;
        Assert.True(before >= 0);
        measurement.Unknown();
        measurement.Dispose();
        measurement.Dispose();
        listener.RecordObservableInstruments();
        Assert.Equal(before + 2, failures);
        Assert.Equal(1, counts);
        Assert.Equal(1, durations);
        Assert.Equal("unknown", result);
    }
}
