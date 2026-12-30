/// <summary>仅在隔离子进程中受理压测批次，独立维护容器、数据库连接池、本机队列及 CAP 发布端。</summary>
internal static class Writer
{
    /// <summary>描述一个合成写入或纯分发请求，使用同机单调时钟关联父进程。</summary>
    /// <param name="Number">全局唯一的业务标识，重放用例显式复用。</param>
    /// <param name="Account">本次写入的账户标识。</param>
    /// <param name="Amount">金额，换参冲突用例使用不同值。</param>
    internal sealed record Order(string Number, long Account, int Amount = 1);

    /// <summary>从父进程接收同一并发波次中路由到当前实例的请求。</summary>
    /// <param name="Mode">选择纯分发、数据库事务、完整交易或提交后退出。</param>
    /// <param name="Start">父进程开启本批次的时间戳。</param>
    /// <param name="Orders">已经按节点分组的交易。</param>
    internal sealed record Batch(string Mode, long Start, Order[] Orders);

    /// <summary>保存已观测的请求结果和各阶段实际耗时，单位为毫秒。</summary>
    /// <param name="Number">原业务编号。</param>
    /// <param name="Balance">入账后余额，未执行业务时为空。</param>
    /// <param name="Status">完成、处理中或参数冲突。</param>
    /// <param name="Admission">等待本机处理名额的耗时。</param>
    /// <param name="Returned">从本批次出发至处理返回的耗时。</param>
    /// <param name="Commit">从本批次出发至数据库确认提交的耗时。</param>
    /// <param name="Transactions">实际持有事务的总耗时。</param>
    /// <param name="Rollbacks">确认回滚次数。</param>
    /// <param name="Opens">逻辑连接的成功打开次数。</param>
    /// <param name="OpenMs">打开连接的总耗时，包括从连接池取得连接的时间。</param>
    /// <param name="Commands">EF 发送的驱动命令数量。</param>
    /// <param name="CommandMs">驱动返回之前的命令耗时总和。</param>
    internal sealed record Sample(string Number, decimal? Balance, string Status, double Admission,
        double Returned, double Commit, double Transactions, int Rollbacks, int Opens, double OpenMs,
        int Commands, double CommandMs);

    /// <summary>同一进程本批次完成的请求及资源计数。</summary>
    /// <param name="Samples">按输入顺序排列的测量值。</param>
    /// <param name="Process">当前进程的独立采样结果。</param>
    internal sealed record Result(Sample[] Samples, JsonElement Process);

    /// <summary>不依赖数据库的内存命令，用于隔离分发路径。</summary>
    private sealed record Ping : ICommand<int>;

    /// <summary>不依赖数据库的查询，用于隔离查询管线。</summary>
    private sealed record Read : IQuery<int>;

    /// <summary>返回可被调用端核对的结果，避免在纯分发测量中引入数据库或网络调用。</summary>
    private sealed class Local : ICommandHandler<Ping, int>, IQueryHandler<Read, int>
    {
        /// <summary>为内存命令返回固定的确认码。</summary>
        /// <param name="command">当前无载荷命令。</param>
        /// <param name="ct">由分发入口检查的取消令牌。</param>
        /// <returns>用于区分命令和查询的结果。</returns>
        public Task<int> HandleAsync(Ping command, CancellationToken ct) => Task.FromResult(1);

        /// <summary>从内存读取固定的查询结果。</summary>
        /// <param name="query">当前无载荷查询。</param>
        /// <param name="ct">由分发入口检查的取消令牌。</param>
        /// <returns>用于核对查询路由的结果。</returns>
        public Task<int> HandleAsync(Read query, CancellationToken ct) => Task.FromResult(2);
    }

    internal const int Repeats = 512;

    /// <summary>在独立作用域内连续分发，减少跨进程通信对微小调用的影响。</summary>
    /// <param name="services">当前写入实例的最小化服务容器。</param>
    /// <param name="mode">命令或查询。</param>
    /// <param name="ct">本次运行的总取消信号。</param>
    /// <returns>所有分发结果均与预期一致时完成。</returns>
    private static async Task Dispatch(IServiceProvider services, string mode, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var command = new Ping();
        var query = new Read();
        for (int i = 0; i < Repeats; i++)
        {
            if (mode == "command") Check(await dispatcher.SendAsync(command, ct) == 1, "命令路由");
            else Check(await dispatcher.QueryAsync(query, ct) == 2, "查询路由");
        }
    }

    /// <summary>从父进程逐批读取合成交易，各批内并行执行。提交后退出用例故意丢失客户端响应。</summary>
    /// <returns>输入流关闭后正常停止，未知结果和基础设施故障直接导致进程失败。</returns>
    internal static async Task Run()
    {
        using var timing = new WriteTiming();
        using var window = new RuntimeWindow();
        using var writer = Payments.CreateBatch();
        using var db = Payments.DatabaseOnly();
        using var admission = new PaymentAdmission(12, 256);
        await using var local = new ServiceCollection().AddNexDDD().AddHandler<Local>().Services.BuildServiceProvider(true);
        await writer.StartAsync();
        var messaging = new Payments(writer);
        var database = new Payments(db);
        Console.WriteLine("@ready");
        while (await Console.In.ReadLineAsync() is { } input)
        {
            var batch = JsonSerializer.Deserialize<Batch>(input)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = batch.Orders.Select(async order =>
            {
                await gate.Task;
                var ct = timeout.Token;
                var entered = Stopwatch.GetTimestamp();
                var state = timing.Start();
                var status = "ok";
                decimal? balance = null;
                double wait = 0;
                if (batch.Mode is "command" or "query")
                    await Dispatch(local, batch.Mode, ct);
                else
                {
                    using var slot = await admission.EnterAsync(ct);
                    Check(slot != null, "超过试点入口的等待上限");
                    wait = Stopwatch.GetElapsedTime(entered).TotalMilliseconds;
                    var pay = batch.Mode == "database" ? database : messaging;
                    var payment = new PostPayment(order.Account, "P", "M", order.Number, order.Amount);
                    try
                    {
                        var receipt = await pay.Post(1, payment, ct);
                        if (batch.Mode == "exit") Environment.Exit(77);
                        Check(receipt.PaymentNo == order.Number, "入账回执");
                        balance = receipt.Balance;
                    }
                    catch (IdempotencyException e) when (e.Status is ClaimStatus.Processing or ClaimStatus.Conflict)
                    {
                        status = e.Status.ToString();
                    }
                }
                return new Sample(order.Number, balance, status, wait, Stopwatch.GetElapsedTime(batch.Start).TotalMilliseconds,
                    state.Commit == 0 ? 0 : Stopwatch.GetElapsedTime(batch.Start, state.Commit).TotalMilliseconds,
                    state.TransactionMs, state.Rollbacks, state.Opens, state.OpenMs, state.Commands, state.CommandMs);
            }).ToArray();
            window.Begin();
            gate.SetResult();
            var samples = await Task.WhenAll(requests);
            var resources = window.End();
            Console.WriteLine("@" + JsonSerializer.Serialize(new { Samples = samples, Process = resources }));
        }
        await writer.StopAsync();
    }
}
