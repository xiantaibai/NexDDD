/// <summary>协调独立写入进程、真实消费宿主以及同一组隔离服务，校验热账户路由和节点切换。</summary>
/// <param name="log">两个正式消费组的实际投递观察器。</param>
/// <param name="pay">仅用于建库及复核业务事实的独立作用域入口。</param>
/// <param name="file">逐行写入的原始样本，失败时保留已经记录的部分。</param>
/// <param name="sql">连接到本次试点数据库的统计连接。</param>
internal sealed class Cluster(DeliveryLog log, Payments pay, StreamWriter file, NpgsqlConnection sql)
{
    private readonly List<WriterNode> _nodes = [];
    private readonly Dictionary<long, int> _counts = [];
    private int _sequence;

    /// <summary>在全新容器内测量独立进程。仅在各组、故障恢复与最终对账均通过时输出完成标记。</summary>
    /// <param name="output">未被使用的结果路径。</param>
    /// <param name="smoke">为真时只覆盖两实例的小规模流程，不能代替完整矩阵。</param>
    /// <param name="rolling">只轮换两个独立写入实例并核对停机期间受理的交易及原号重放。</param>
    /// <returns>完成或抛出首个异常，任何中断都尝试清理全部子进程。</returns>
    internal static async Task Run(string output, bool smoke, bool rolling)
    {
        await using var file = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        var log = new DeliveryLog();
        using var setup = Payments.CreateBatch();
        using var consumers = ConsumerHost.Create(log.Register);
        await Payments.Initialize(setup, batch: true);
        await ConsumerHost.InitializeAsync(consumers);
        await Meter.Initialize();
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        var coordinator = new Payments(setup);
        var cluster = new Cluster(log, coordinator, file, db);
        try
        {
            if (rolling) await cluster.Rotate();
            else await cluster.Matrix(smoke);
            await cluster.Failover();
            await Soak.Reconcile(coordinator, cluster._counts);
        }
        finally
        {
            await Task.WhenAll(cluster._nodes.Select(n => n.DisposeAsync().AsTask()));
            await consumers.StopAsync();
        }
        Check(log.Errors == 0 && log.Unknown == 0, "停止消费时有异常或未决");
        await file.WriteLineAsync(JsonSerializer.Serialize(new { completed = true, smoke,
            count = cluster._counts.Values.Sum(), errors = log.Errors, unknown = log.Unknown, retries = log.Retries }));
    }

    /// <summary>逐步增加写入节点，保持同一套消费资源。额外以轮询强制跨进程争写，验证路由失效时的兜底。</summary>
    /// <param name="smoke">缩小场景规模，仅验证协议和持久事实。</param>
    /// <returns>矩阵中所有用例和完整预热通过后完成。</returns>
    private async Task Matrix(bool smoke)
    {
        using var resources = new RuntimeWindow();
        foreach (int nodes in smoke ? new[] { 2 } : [1, 2, 4])
        {
            while (_nodes.Count < nodes)
            {
                var node = new WriterNode();
                _nodes.Add(node);
                await node.Ready();
            }
            Check(_nodes.Select(x => x.Id).Distinct().Count() == nodes, "写入进程号");
            foreach (var mode in new[] { "command", "query", "database", "full" })
            {
                await Measure(resources, mode, "spread", 8, warmup: true);
                var shapes = mode is "query" or "command" ? new[] { "spread" } : ["spread", "mixed", "hot"];
                foreach (var shape in shapes)
                foreach (var width in smoke ? new[] { 8 } : [1, 8, 32, 64, 128, 256])
                    await Measure(resources, mode, shape, width);
                if (nodes > 1 && mode == "full")
                    await Measure(resources, mode, "compete", smoke ? 8 : 32);
            }
        }
    }

    /// <summary>核对每笔回执的连续余额，跨进程的返回顺序不作为入账顺序。</summary>
    /// <param name="orders">本波次的唯一付款号及目标账户。</param>
    /// <param name="samples">实际返回的进程结果。</param>
    private void CheckReceipts(Writer.Order[] orders, Writer.Sample[] samples)
    {
        var accounts = orders.ToDictionary(x => x.Number, x => x.Account);
        foreach (var sample in samples.OrderBy(x => x.Balance))
        {
            var account = accounts[sample.Number];
            var next = _counts.GetValueOrDefault(account) + 1;
            Check(sample.Balance == 200 + next && sample.Commit > 0 && sample.Commit <= sample.Returned &&
                sample.Opens > 0 && sample.Commands > 0 && sample.Transactions > 0, "余额、提交或数据库计量缺失 " + sample.Number);
            _counts[account] = next;
        }
    }

    /// <summary>用固定总并发发起一档请求。完整交易同时观察设备回执和报表，单独统计写入进程及协调消费进程。</summary>
    /// <param name="resources">协调进程的运行时观察器。</param>
    /// <param name="mode">选择内存分发、纯数据库入账或含消息的完整链路。</param>
    /// <param name="shape">分散、八成热点、单热点或刻意跨节点竞争。</param>
    /// <param name="width">所有写入进程合计的请求宽度。</param>
    /// <param name="warmup">预热仍执行对账，但不写入正式计量。</param>
    /// <returns>落盘一组原始记录，任何异常或未决交易立即失败。</returns>
    private async Task Measure(RuntimeWindow resources, string mode, string shape, int width, bool warmup = false)
    {
        var nodes = _nodes.Count;
        var pure = mode is "command" or "query";
        var count = warmup ? width : Math.Max(32, width);
        var rounds = new List<object>();
        var retries = log.Retries;
        await using var reset = new NpgsqlCommand("SELECT pg_stat_statements_reset()", sql);
        await reset.ExecuteNonQueryAsync();
        resources.Begin();
        var timer = Stopwatch.StartNew();
        for (int offset = 0; offset < count; offset += width)
        {
            var orders = Enumerable.Range(offset, width).Select(i =>
            {
                var account = shape is "hot" or "compete" || shape == "mixed" && i % 5 != 4 ? 101 : 102 + i % 32;
                return new Writer.Order($"cluster-{++_sequence:D7}", account);
            }).ToArray();
            var batches = orders.Select((order, i) => (order, node: shape == "compete" || pure ?
                (offset + i) % nodes : PaymentAdmission.Partition(1, order.Account, nodes))).GroupBy(x => x.node)
                .Select(g => (node: _nodes[g.Key], orders: g.Select(x => x.order).ToArray())).ToArray();
            var start = Stopwatch.GetTimestamp();
            var writes = batches.Select(b => b.node.Send(new Writer.Batch(mode, start, b.orders))).ToArray();
            // 观察与写入并行开始；不能等整个批次返回后才测第一条消息。
            var checks = mode == "full" ? orders.ToDictionary(x => x.Number, x => Soak.Verify(log, x.Number, x.Account)) : null;
            var results = await Task.WhenAll(writes);
            var samples = results.SelectMany(x => x.Samples).ToArray();
            Check(samples.Length == width && samples.All(x => x.Status == "ok"), "意外拒绝或交易失败");
            if (!pure) CheckReceipts(orders, samples);
            if (checks != null) await Task.WhenAll(checks.Values);
            var end = new Dictionary<string, double>();
            foreach (var sample in samples)
                end.Add(sample.Number, checks == null ? sample.Returned :
                    Math.Max(sample.Returned, Stopwatch.GetElapsedTime(start, await checks[sample.Number]).TotalMilliseconds));
            rounds.Add(new { orders, results, end });
        }
        timer.Stop();
        var host = resources.End();
        var statements = await Profiles.Calls(sql);
        if (!pure) await Soak.Reconcile(pay, _counts);
        Check(log.Errors == 0 && log.Unknown == 0, "矩阵有失败或未决");
        if (warmup) return;
        var elapsedMs = timer.Elapsed.TotalMilliseconds;
        var operations = count * (pure ? Writer.Repeats : 1);
        await file.WriteLineAsync(JsonSerializer.Serialize(new { nodes, pids = _nodes.Select(n => n.Id), mode, shape,
            width, count, operations, elapsedMs, host, statements, rounds, retries = log.Retries - retries }));
        Console.WriteLine($"多实例 {nodes} {mode} {shape} {width} {operations} 次 {elapsedMs:F1} ms");
    }

    /// <summary>逐个关闭已预热的写入进程，在替代进程就绪前由存活节点收款，再向新进程重交同号付款。</summary>
    /// <returns>每个节点轮换一次，全部回执、余额和投递核对通过后才能进入异常退出演练。</returns>
    private async Task Rotate()
    {
        for (var i = 0; i < 2; i++)
        {
            var node = new WriterNode();
            _nodes.Add(node);
            await node.Ready();
            var order = new Writer.Order($"warm-{i}", 101 + i);
            var result = await node.Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), [order]));
            CheckReceipts([order], result.Samples);
            await Soak.Verify(log, order.Number, order.Account);
        }
        for (var index = 0; index < 2; index++)
        {
            var previous = _nodes[index];
            var stopped = previous.Id;
            _nodes.RemoveAt(index);
            await previous.DisposeAsync();
            var active = _nodes.Single();
            var orders = Enumerable.Range(0, 8).Select(i => new Writer.Order($"roll-{index}-{i}", 101 + i)).ToArray();
            var written = await active.Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), orders));
            CheckReceipts(orders, written.Samples);
            var replacement = new WriterNode();
            _nodes.Insert(index, replacement);
            await replacement.Ready();
            var replay = await replacement.Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), orders));
            Check(replay.Samples.Zip(written.Samples).All(x => x.First.Status == "ok" && x.First.Commit == 0 &&
                x.First.Balance == x.Second.Balance), "新进程未返回持久回执或重复提交");
            await Task.WhenAll(orders.Select(x => Soak.Verify(log, x.Number, x.Account)));
            await Soak.Reconcile(pay, _counts);
            await file.WriteLineAsync(JsonSerializer.Serialize(new { stopped, survivor = active.Id, started = replacement.Id,
                written = written.Samples.Length, replayed = replay.Samples.Length,
                replayCommits = replay.Samples.Count(x => x.Commit > 0) }));
        }
    }

    /// <summary>验证同键并发、换参拒绝、进程丢失确认后的原号重放和两个消费组的唯一效果。</summary>
    /// <returns>故障后的持久余额与回执一致才完成。</returns>
    private async Task Failover()
    {
        var same = new Writer.Order("cluster-same", 138);
        var race = await Task.WhenAll(_nodes.Select(n => n.Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), [same]))));
        var replies = race.SelectMany(x => x.Samples).ToArray();
        Check(replies.Count(x => x.Commit > 0) == 1 &&
            replies.All(x => x.Status == "Processing" || x.Balance == 201), "独立写入实例同号竞争");
        await Soak.Verify(log, same.Number, same.Account);
        _counts.Add(same.Account, 1);
        var conflict = await _nodes[0].Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), [same with { Amount = 2 }]));
        Check(conflict.Samples.Single().Status == "Conflict", "跨进程换参");
        var interrupted = new Writer.Order("cluster-exit", 139);
        await _nodes[^1].Interrupt(interrupted);
        var replay = await _nodes[0].Send(new Writer.Batch("full", Stopwatch.GetTimestamp(), [interrupted]));
        Check(replay.Samples.Single() is { Balance: 201, Commit: 0 }, "重启前回执重放");
        await Soak.Verify(log, interrupted.Number, interrupted.Account);
        _counts.Add(interrupted.Account, 1);
        await file.WriteLineAsync(JsonSerializer.Serialize(new { failover = true, winnerCount = replies.Count(x => x.Commit > 0),
            changed = conflict.Samples.Single().Status, interrupted = _nodes[^1].Id, replayed = _nodes[0].Id,
            balance = replay.Samples.Single().Balance, processing = replies.Count(x => x.Status == "Processing") }));
    }
}
