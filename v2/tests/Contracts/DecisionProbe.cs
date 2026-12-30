using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using NexDDD.Diagnostics;

namespace NexDDD.Tests.Contracts;

/// <summary>在当前测试的异步调用链中收集真实框架决策，可选在数据库提交回调中注入故障。</summary>
internal sealed class DecisionProbe : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly AsyncLocal<bool> _active = new();
    private readonly ConcurrentQueue<(string Stage, string Result)> _samples = new();
    private int _commitCallbacks;

    /// <summary>启动进程内监听器，忽略其他测试和基础设施的并发调用，不在可能被隔离的回调内断言。</summary>
    /// <param name="breakCommit">为真时让数据库提交的计数回调抛错，验证上层仍能拿到正确回执。</param>
    internal DecisionProbe(bool breakCommit = false)
    {
        _active.Value = true;
        _listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == NexDiagnostics.Name &&
                (instrument.Name == "nexddd.decisions" || breakCommit && instrument.Name == "nexddd.operations"))
                target.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!_active.Value) return;
            string stage = "", result = "";
            foreach (var tag in tags)
            {
                if (tag.Key == "stage" && tag.Value is string key) stage = key;
                if (tag.Key == "result" && tag.Value is string state) result = state;
            }
            if (instrument.Name == "nexddd.decisions")
                _samples.Enqueue(tags.Length == 2 && value == 1 ? (stage, result) : ("", ""));
            else if (stage == "db.commit")
            {
                Interlocked.Increment(ref _commitCallbacks);
                throw new InvalidOperationException("模拟提交计数监听器故障");
            }
        });
        _listener.Start();
    }

    /// <summary>返回实际触发的故障次数，防止没有进入注入路径时误报通过。</summary>
    internal int CommitCallbacks => Volatile.Read(ref _commitCallbacks);

    /// <summary>按接收顺序读取指定阶段结果，同时检查是否有空值、额外维度或非单次计数。</summary>
    /// <param name="stage">待验证的框架阶段。</param>
    /// <returns>该阶段的结果序列，未出现时为空。</returns>
    internal string[] Results(string stage)
    {
        Assert.DoesNotContain(_samples, sample => sample.Stage.Length == 0 || sample.Result.Length == 0);
        return _samples.Where(sample => sample.Stage == stage).Select(sample => sample.Result).ToArray();
    }

    /// <summary>关闭当前测试的观察并释放全部订阅，不跨测试持有回调。</summary>
    public void Dispose()
    {
        _active.Value = false;
        _listener.Dispose();
    }
}
