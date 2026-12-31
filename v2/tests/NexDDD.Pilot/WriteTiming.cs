using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NexDDD.Diagnostics;

/// <summary>在专用写入进程中按异步调用链记录 EF 实际命令及事务边界，不读取命令内容和连接信息。</summary>
internal sealed class WriteTiming : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    /// <summary>同一笔入账共享的累加器，涵盖已回滚的尝试和最后成功的一次。</summary>
    internal sealed class Attempt
    {
        internal int Commands, Opens, Rollbacks;
        internal double CommandMs, OpenMs, TransactionMs, QueueMs, BeforeTransactionMs, CommitMs;
        internal int QueueSamples, FlushSamples;
        internal double FlushMs;
        internal long Began, Commit, FirstPermit, Committing;
    }

    private readonly AsyncLocal<Attempt?> _current = new();
    private readonly List<IDisposable> _subscriptions = [];

    /// <summary>观察本进程的 EF 调用，长测和并发计量时一并收集同一入账调用链上的本机排队时间。</summary>
    /// <param name="includeQueue">只在需要分段定位时启用，独立写入基准保持原有采集范围。</param>
    /// <param name="includeFlush">分散账户专项才订阅阶段耗时，识别数据库已提交后向 CAP 转交的时间。</param>
    internal WriteTiming(bool includeQueue = false, bool includeFlush = false)
    {
        _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        if (!includeQueue && !includeFlush) return;
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, target) =>
            {
                if (instrument.Meter.Name == NexDiagnostics.Name &&
                    (includeQueue && instrument.Name == "nexddd.queue.wait" ||
                     includeFlush && instrument.Name == "nexddd.duration"))
                    target.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, ms, tags, _) =>
        {
            if (_current.Value is not { } attempt) return;
            if (instrument.Name == "nexddd.duration")
            {
                foreach (var tag in tags)
                {
                    if (tag.Key != "stage" || tag.Value is not "cap.flush") continue;
                    attempt.FlushMs += ms;
                    attempt.FlushSamples++;
                }
                return;
            }
            if (attempt.QueueSamples == 0) attempt.FirstPermit = Stopwatch.GetTimestamp();
            attempt.QueueSamples++;
            attempt.QueueMs += ms;
        });
        _subscriptions.Add(listener);
        listener.Start();
    }

    /// <summary>在调用方独立的执行上下文内开始计量，不能用于同一调用链中的并行子操作。</summary>
    /// <returns>本次逻辑请求的计数器，异步方法返回后由调用者读取。</returns>
    internal Attempt Start() => _current.Value = new Attempt();

    /// <summary>停止归集当前写入的数据库事件，防止将随后核对设备和报表的查询计入交易。</summary>
    internal void Finish() => _current.Value = null;

    /// <summary>仅订阅 EF 的连接、驱动命令和事务事件。</summary>
    /// <param name="source">运行时发现的诊断源。</param>
    public void OnNext(DiagnosticListener source)
    {
        if (source.Name == "Microsoft.EntityFrameworkCore")
            _subscriptions.Add(source.Subscribe(this, name =>
                name == RelationalEventId.ConnectionOpened.Name || name == RelationalEventId.CommandExecuted.Name ||
                name == RelationalEventId.CommandError.Name || name == RelationalEventId.TransactionStarted.Name ||
                name == RelationalEventId.TransactionCommitting.Name ||
                name == RelationalEventId.TransactionCommitted.Name || name == RelationalEventId.TransactionRolledBack.Name));
    }

    /// <summary>按逻辑交易累计取连接时长和事务持有时间，同一请求可以有多个回滚事务。</summary>
    /// <param name="item">仅使用事件的类型和时长，不输出原始载荷。</param>
    public void OnNext(KeyValuePair<string, object?> item)
    {
        if (_current.Value is not { } state) return;
        if (item.Value is CommandEndEventData command)
        {
            state.Commands++;
            state.CommandMs += command.Duration.TotalMilliseconds;
            if (state.Began == 0) state.BeforeTransactionMs += command.Duration.TotalMilliseconds;
        }
        else if (item.Value is ConnectionEndEventData connection)
        {
            state.Opens++;
            state.OpenMs += connection.Duration.TotalMilliseconds;
        }
        else if (item.Key == RelationalEventId.TransactionStarted.Name)
            state.Began = Stopwatch.GetTimestamp();
        else if (item.Key == RelationalEventId.TransactionCommitting.Name)
            state.Committing = Stopwatch.GetTimestamp();
        else if (state.Began != 0 && (item.Key == RelationalEventId.TransactionCommitted.Name ||
                 item.Key == RelationalEventId.TransactionRolledBack.Name))
        {
            var now = Stopwatch.GetTimestamp();
            state.TransactionMs += Stopwatch.GetElapsedTime(state.Began, now).TotalMilliseconds;
            state.Began = 0;
            if (item.Key == RelationalEventId.TransactionRolledBack.Name) state.Rollbacks++;
            else
            {
                state.Commit = now;
                if (state.Committing != 0)
                    state.CommitMs += Stopwatch.GetElapsedTime(state.Committing, now).TotalMilliseconds;
            }
            state.Committing = 0;
        }
    }

    /// <summary>观察流报告错误时中止本次计量，不将证据缺失解释为零。</summary>
    /// <param name="error">诊断源异常。</param>
    public void OnError(Exception error) => throw new InvalidOperationException("数据库计量中断", error);

    /// <summary>诊断流结束后由宿主统一负责释放订阅。</summary>
    public void OnCompleted() { }

    /// <summary>停止诊断源发现并释放已建立的监听。</summary>
    public void Dispose()
    {
        foreach (var subscription in _subscriptions) subscription.Dispose();
    }
}
