/// <summary>管理单个本机写入子进程的输入、输出及退出期限，只通过标准流传递合成订单和计量结果。</summary>
internal sealed class WriterNode : IAsyncDisposable
{
    private readonly Process _process;

    /// <summary>启动同一试点程序集的独立写入模式，隔离服务参数仅通过父进程环境继承。</summary>
    internal WriterNode()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(WriterNode).Assembly.Location);
        start.ArgumentList.Add("writer");
        _process = Process.Start(start) ?? throw new InvalidOperationException("无法启动写入实例");
    }

    /// <summary>操作系统分配的真实进程号，用于确认各实例相互独立。</summary>
    internal int Id => _process.Id;

    /// <summary>过滤宿主启动日志，仅读取带有协议标识的响应。</summary>
    /// <returns>去掉标识的载荷，进程提前退出或超过期限时中断当前场景。</returns>
    private async Task<string> Read()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        while (await _process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            if (line.StartsWith('@')) return line[1..];
        throw new InvalidOperationException($"写入进程 {Id} 未返回结果");
    }

    /// <summary>确认写入宿主已就绪后才允许预热。</summary>
    /// <returns>启动信号不匹配时拒绝继续。</returns>
    internal async Task Ready() => Check(await Read() == "ready", "写入实例启动");

    /// <summary>发送本实例负责的一批请求，核对进程标识、数量和付款号顺序。</summary>
    /// <param name="batch">当前并发波次内的请求子集。</param>
    /// <returns>独立进程报告的交易和资源观测，丢失响应不自动重发。</returns>
    internal async Task<Writer.Result> Send(Writer.Batch batch)
    {
        await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(batch));
        var result = JsonSerializer.Deserialize<Writer.Result>(await Read())!;
        Check(result.Process.GetProperty("pid").GetInt32() == Id &&
            result.Samples.Select(x => x.Number).SequenceEqual(batch.Orders.Select(x => x.Number)),
            "进程回执与请求不匹配");
        return result;
    }

    /// <summary>在交易持久化后、客户端收到响应前中断进程，模拟调用方丢失确认。</summary>
    /// <param name="order">将在另一节点使用原付款号重放的请求。</param>
    /// <returns>只有到达预设中断点才能核对退出码。</returns>
    internal async Task Interrupt(Writer.Order order)
    {
        await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
            new Writer.Batch("exit", Stopwatch.GetTimestamp(), [order])));
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Check(_process.ExitCode == 77, "提交后中断点");
    }

    /// <summary>关闭本进程输入并等待宿主自行退出，仅在超时后结束已创建的子进程。</summary>
    /// <returns>试点子进程退出且释放句柄后完成，非预期失败向上抛出。</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_process.HasExited) return;
            _process.StandardInput.Close();
            var drain = _process.StandardOutput.ReadToEndAsync();
            try
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await drain;
                Check(_process.ExitCode == 0, "写入进程停止");
            }
            finally
            {
                if (!_process.HasExited) _process.Kill(true);
            }
        }
        finally { _process.Dispose(); }
    }
}
