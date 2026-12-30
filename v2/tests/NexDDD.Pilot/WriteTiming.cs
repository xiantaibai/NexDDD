using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>在专用写入进程中按异步调用链记录 EF 实际命令及事务边界，不读取命令内容和连接信息。</summary>
internal sealed class WriteTiming : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    /// <summary>同一笔入账共享的累加器，涵盖已回滚的尝试和最后成功的一次。</summary>
    internal sealed class Attempt
    {
        internal int Commands, Opens, Rollbacks;
        internal double CommandMs, OpenMs, TransactionMs;
        internal long Began, Commit;
    }

    private readonly AsyncLocal<Attempt?> _current = new();
    private readonly List<IDisposable> _subscriptions = [];

    /// <summary>注册对本进程已有及后续创建的 EF 诊断源的观察。</summary>
    internal WriteTiming() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

    /// <summary>在调用方独立的执行上下文内开始计量，不能用于同一调用链中的并行子操作。</summary>
    /// <returns>本次逻辑请求的计数器，异步方法返回后由调用者读取。</returns>
    internal Attempt Start() => _current.Value = new Attempt();

    /// <summary>仅订阅 EF 的连接、驱动命令和事务事件。</summary>
    /// <param name="source">运行时发现的诊断源。</param>
    public void OnNext(DiagnosticListener source)
    {
        if (source.Name == "Microsoft.EntityFrameworkCore")
            _subscriptions.Add(source.Subscribe(this, name =>
                name == RelationalEventId.ConnectionOpened.Name || name == RelationalEventId.CommandExecuted.Name ||
                name == RelationalEventId.CommandError.Name || name == RelationalEventId.TransactionStarted.Name ||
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
        }
        else if (item.Value is ConnectionEndEventData connection)
        {
            state.Opens++;
            state.OpenMs += connection.Duration.TotalMilliseconds;
        }
        else if (item.Key == RelationalEventId.TransactionStarted.Name)
            state.Began = Stopwatch.GetTimestamp();
        else if (state.Began != 0 && (item.Key == RelationalEventId.TransactionCommitted.Name ||
                 item.Key == RelationalEventId.TransactionRolledBack.Name))
        {
            var now = Stopwatch.GetTimestamp();
            state.TransactionMs += Stopwatch.GetElapsedTime(state.Began, now).TotalMilliseconds;
            state.Began = 0;
            if (item.Key == RelationalEventId.TransactionRolledBack.Name) state.Rollbacks++;
            else state.Commit = now;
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
