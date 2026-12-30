using System.Diagnostics.Metrics;

/// <summary>按批次测量当前应用进程的 CPU、分配、回收、工作集与线程池，定时采样驱动的连接池计数。</summary>
internal sealed class RuntimeWindow : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly MeterListener _listener = new();
    private readonly int[] _collections = new int[3];
    private long _bytes;
    private TimeSpan _cpu;
    private long _start;
    private int _threads, _used, _pending, _current;
    private long _backlog;
    private bool _observed;
    private Timer? _timer;

    /// <summary>只订阅驱动的计数值，不采集连接字符串、查询文本或原始标签。</summary>
    internal RuntimeWindow()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.IsObservable &&
                instrument.Name is "db.client.connection.count" or "db.client.connection.npgsql.pending_requests")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>((i, n, tags, _) => Count(i.Name, n, tags));
        _listener.SetMeasurementEventCallback<long>((i, n, tags, _) => Count(i.Name, (int)n, tags));
        _listener.Start();
    }

    /// <summary>累加单次采样中所有连接池的在用连接，记录单池最大等待数。</summary>
    /// <param name="name">驱动指标名称。</param>
    /// <param name="value">本次可观察计数。</param>
    /// <param name="tags">仅检查连接使用状态，其他标签忽略。</param>
    private void Count(string name, int value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (name == "db.client.connection.npgsql.pending_requests")
        {
            _pending = Math.Max(_pending, value);
            return;
        }
        foreach (var tag in tags)
        {
            if (tag.Key != "db.client.connection.state") continue;
            _observed = true;
            if (tag.Value is "used") _current += value;
        }
    }

    /// <summary>采集线程和连接高水位，避免并行计时回调互相覆盖。</summary>
    private void Sample()
    {
        lock (_listener)
        {
            if (_timer == null) return;
            _threads = Math.Max(_threads, ThreadPool.ThreadCount);
            _backlog = Math.Max(_backlog, ThreadPool.PendingWorkItemCount);
            _current = 0;
            _listener.RecordObservableInstruments();
            _used = Math.Max(_used, _current);
        }
    }

    /// <summary>开始一个互不重叠的批次，不主动触发垃圾回收。</summary>
    internal void Begin()
    {
        lock (_listener)
        {
            Check(_timer == null, "采样窗口重叠");
            _process.Refresh();
            _cpu = _process.TotalProcessorTime;
            _bytes = GC.GetTotalAllocatedBytes(true);
            for (int i = 0; i < 3; i++) _collections[i] = GC.CollectionCount(i);
            _threads = _pending = _used = 0;
            _backlog = 0;
            _observed = false;
            _start = Stopwatch.GetTimestamp();
            _timer = new Timer(_ => Sample(), null, 0, 10);
        }
    }

    /// <summary>结束当前批次，用处理器时间差值统计应用 CPU，排除独立数据库和消息服务进程。</summary>
    /// <returns>可序列化的独立进程证据。驱动指标不可用时显式标记，避免误报零占用。</returns>
    internal object End()
    {
        lock (_listener)
        {
            Sample();
            _timer!.Dispose();
            _timer = null;
            _process.Refresh();
            return new
            {
                pid = Environment.ProcessId, cores = Environment.ProcessorCount,
                elapsedMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds,
                cpuMs = (_process.TotalProcessorTime - _cpu).TotalMilliseconds,
                allocated = GC.GetTotalAllocatedBytes(true) - _bytes, rss = _process.WorkingSet64,
                gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - _collections[i]).ToArray(),
                threads = _threads, threadQueue = _backlog, poolObserved = _observed,
                busyConnections = _used, poolPending = _pending
            };
        }
    }

    /// <summary>终止剩余计时并取消本次试点的进程级订阅。</summary>
    public void Dispose()
    {
        lock (_listener)
        {
            _timer?.Dispose();
            _timer = null;
            _listener.Dispose();
            _process.Dispose();
        }
    }
}
