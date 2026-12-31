/// <summary>使用交易示例默认入口限制，分别测量突发请求的拒绝、成功入账和两组消费完成情况。</summary>
internal static class Capacity
{
    /// <summary>记录从整批发出到请求返回、核对结束的时间。拒绝请求没有余额和数据库写入。</summary>
    /// <param name="Account">合成账户编号。</param>
    /// <param name="Balance">成功后的余额，未获许可时为空。</param>
    /// <param name="Returned">入账或拒绝返回的毫秒数。</param>
    /// <param name="End">成功时两组消费核对结束的毫秒数。</param>
    /// <param name="Commands">本次入账的数据库命令数。</param>
    /// <param name="Opens">本次入账的连接打开数。</param>
    /// <param name="Rollbacks">确认回滚次数。</param>
    private sealed record Result(long Account, decimal? Balance, double Returned, double? End,
        int Commands, int Opens, int Rollbacks);

    /// <summary>用默认的两秒等待期限申请名额，返回入账结果后立即释放，再独立核对消费。</summary>
    /// <param name="slot">发出本批请求时即已登记的许可申请，只等待一次。</param>
    /// <param name="pay">真实入账服务。</param>
    /// <param name="log">两个消费组的投递观察器。</param>
    /// <param name="timing">按异步调用链记录入账成本的观察器。</param>
    /// <param name="order">本次合成订单。</param>
    /// <param name="start">所有请求共用的批次起点。</param>
    /// <param name="ct">只由整批测试的故障期限触发。</param>
    /// <returns>入口拒绝单独计数，业务异常和投递失败直接中止测试。</returns>
    private static async Task<Result> Send(ValueTask<IDisposable?> slot, Payments pay, DeliveryLog log,
        WriteTiming timing, Writer.Order order, long start, CancellationToken ct)
    {
        Receipt receipt;
        WriteTiming.Attempt cost;
        double returned;
        using (var permit = await slot)
        {
            if (permit == null)
                return new(order.Account, null, Stopwatch.GetElapsedTime(start).TotalMilliseconds, null, 0, 0, 0);
            cost = timing.Start();
            try
            {
                receipt = await pay.Post(1, new PostPayment(order.Account, "P", "M", order.Number, 1), ct);
                returned = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            finally { timing.Finish(); }
        }
        Check(receipt.PaymentNo == order.Number && cost.Commit > 0, "付款号或提交确认缺失");
        var end = await Soak.Verify(log, order.Number, order.Account);
        return new(order.Account, receipt.Balance, returned, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds,
            cost.Commands, cost.Opens, cost.Rollbacks);
    }

    /// <summary>从三十二到五百一十二请求逐档施压，分别预热分散账户和单热点，每档完成三批独立对账。</summary>
    /// <param name="output">全新的逐行记录文件。中途失败不写完成标记。</param>
    /// <returns>核对余额、流水、投递与资源后正常停止宿主，释放本轮独占实例。</returns>
    internal static async Task Run(string output)
    {
        await using var file = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        var log = new DeliveryLog();
        using var writer = Payments.CreateBatch();
        using var consumers = ConsumerHost.Create(log.Register);
        await Payments.Initialize(writer, batch: true);
        await writer.StartAsync();
        await ConsumerHost.InitializeAsync(consumers);
        await Meter.Initialize();
        var pay = new Payments(writer);
        using var admission = new PaymentAdmission();
        using var timing = new WriteTiming();
        using var resources = new RuntimeWindow();
        var counts = new Dictionary<long, int>();
        foreach (var shape in new[] { "spread", "hot" })
        foreach (var width in new[] { 12, 32, 64, 128, 256, 512 })
        for (var round = 1; round <= (width == 12 ? 1 : 3); round++)
        {
            var orders = Enumerable.Range(0, width).Select(i => new Writer.Order(
                $"capacity-{shape}-{width}-{round}-{i}", shape == "hot" ? 101 : 102 + i % 32)).ToArray();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var pause = GC.GetTotalPauseDuration();
            resources.Begin();
            var start = Stopwatch.GetTimestamp();
            // 让所有请求先到达入口，再启动首笔业务，保证每档观察到的是同一时刻的突发量。
            var slots = orders.Select(_ => admission.EnterAsync(2000, timeout.Token)).ToArray();
            var samples = await Task.WhenAll(orders.Select((order, i) =>
                Send(slots[i], pay, log, timing, order, start, timeout.Token)));
            var host = resources.End();
            var gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            foreach (var row in samples.Where(x => x.Balance.HasValue).OrderBy(x => x.Balance))
            {
                var next = counts.GetValueOrDefault(row.Account) + 1;
                Check(row.Balance == 200 + next, "阶梯压测回执与余额不符");
                counts[row.Account] = next;
            }
            await Soak.Reconcile(pay, counts);
            Check(log.Errors == 0 && log.Unknown == 0, "阶梯压测消费异常");
            await file.WriteLineAsync(JsonSerializer.Serialize(new { shape, width, round, samples, gcPauseMs, host }));
        }
        await consumers.StopAsync();
        await writer.StopAsync();
        Check(log.Errors == 0 && log.Unknown == 0, "停止后发现消费错误");
        await file.WriteLineAsync(JsonSerializer.Serialize(new { completed = true, count = counts.Values.Sum(),
            errors = log.Errors, unknown = log.Unknown, retries = log.Retries }));
    }
}
