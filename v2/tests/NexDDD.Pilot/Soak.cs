/// <summary>以固定到达节奏持续提交混合热点交易，逐笔核实设备、报表和账务，按分钟记录进程资源。</summary>
internal static class Soak
{
    /// <summary>保存同一笔交易在驱动端观察到的连续时间点，不存储付款号或业务内容。</summary>
    internal sealed class Timeline
    {
        internal long Device, CheckedDevice, Report;
    }

    /// <summary>验证两个独立消费组收到同一通知，并核实唯一设备指令、回执和报表。</summary>
    /// <param name="log">当前宿主的真实投递观察器。</param>
    /// <param name="number">只使用一次的交易编号。</param>
    /// <param name="account">预期入账账户。</param>
    /// <param name="timeline">长测时记录各次等待和核对结束的时刻。两组消费可并行，后一次等待只代表剩余时间。</param>
    /// <returns>完成所有核对后的时间戳。投递超时、消息不符或重复写入均导致测试失败。</returns>
    internal static async Task<long> Verify(DeliveryLog log, string number, long account, Timeline? timeline = null)
    {
        var message = await log.Wait(1, number, PaymentRoutes.Device);
        if (timeline != null) timeline.Device = Stopwatch.GetTimestamp();
        Check(message.Data.Deserialize<PaymentNotice>() == new PaymentNotice(number, account, 1, false), "通知内容 " + number);
        await Meter.Receive(message);
        if (timeline != null) timeline.CheckedDevice = Stopwatch.GetTimestamp();
        var report = await log.Wait(1, number, PaymentRoutes.Report);
        if (timeline != null) timeline.Report = Stopwatch.GetTimestamp();
        Check(report.MessageId == message.MessageId, "两组通知号 " + number);
        await Concurrency.AssertReport(message);
        log.Forget(message);
        return Stopwatch.GetTimestamp();
    }

    /// <summary>用独立作用域核对每个账户的金额、版本，以及流水总数。初始余额为两百。</summary>
    /// <param name="pay">用于进入已授权租户的交易宿主。</param>
    /// <param name="counts">每个账户已经核实的笔数。</param>
    /// <returns>全部持久事实一致才返回，避免只根据内存回执判定成功。</returns>
    internal static Task<bool> Reconcile(Payments pay, Dictionary<long, int> counts) =>
        pay.InScope(1, "cashier", async sp =>
        {
            var db = sp.GetRequiredService<TradingContext>();
            var accounts = await db.Set<Account>().AsNoTracking().Where(a => a.Id >= 101 && a.Id <= 140)
                .Select(a => new { a.Id, a.Balance, a.Version }).ToArrayAsync();
            Check(accounts.Length == 40 && accounts.All(a => a.Balance == 200 + counts.GetValueOrDefault(a.Id)
                && a.Version == 1 + counts.GetValueOrDefault(a.Id)), "余额及版本");
            var rows = await db.Set<Ledger>().Where(r => r.Scope == "tenant/1")
                .GroupBy(r => r.AccountId).Select(g => new { Id = g.Key, Count = g.Count() }).ToArrayAsync();
            Check(rows.Length == counts.Count && rows.All(r => counts.GetValueOrDefault(r.Id) == r.Count), "分账户流水");
            return true;
        });

    /// <summary>每秒最多一批十笔，八笔写同一账户。上一批未结束时不追赶补发，记录慢批次和实际完成量。</summary>
    /// <param name="minutes">隔离压测的分钟数，一至一百二十，正式长测至少三十。</param>
    /// <param name="output">按分钟写入的独立证据文件，禁止覆盖已有文件。</param>
    /// <returns>停机后全部检查通过才写入完成标记，业务失败立即停止。</returns>
    internal static async Task Run(int minutes, string output)
    {
        Check(minutes is >= 1 and <= 120, "持续分钟数");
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
        var counts = new Dictionary<long, int>();
        using var timing = new WriteTiming(includeQueue: true);
        using var process = Process.GetCurrentProcess();
        var start = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(true);
        var batch = 0;
        for (int minute = 1; minute <= minutes; minute++)
        {
            var durations = new List<double>();
            double longest = 0;
            object? slowest = null;
            while (start.Elapsed < TimeSpan.FromMinutes(minute))
            {
                var batchSeconds = start.Elapsed.TotalSeconds;
                var pause = GC.GetTotalPauseDuration();
                var since = Stopwatch.GetTimestamp();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var jobs = Enumerable.Range(0, 10).Select(async i =>
                {
                    var id = i < 8 ? 101 : 102 + (batch * 2 + i) % 32;
                    var number = $"soak-{batch}-{i}";
                    var timeline = new Timeline();
                    var attempt = timing.Start();
                    var sent = Stopwatch.GetTimestamp();
                    var receipt = await pay.Post(1, new PostPayment(id, "P", "M", number, 1), timeout.Token);
                    var returned = Stopwatch.GetTimestamp();
                    timing.Finish();
                    Check(receipt.PaymentNo == number, "付款号");
                    var finish = await Verify(log, number, id, timeline);
                    return (id, receipt.Balance, attempt, sent, returned, timeline, finish);
                }).ToArray();
                var results = await Task.WhenAll(jobs);
                foreach (var row in results.OrderBy(x => x.Balance))
                {
                    var next = counts.GetValueOrDefault(row.id) + 1;
                    Check(row.Balance == 200 + next, "连续回执余额");
                    counts[row.id] = next;
                }
                batch++;
                var ms = Stopwatch.GetElapsedTime(since).TotalMilliseconds;
                durations.Add(ms);
                if (ms > longest)
                {
                    longest = ms;
                    // 取同一批最后完成的那笔。分段相加才有意义，不能相加各请求的最大值。
                    var last = results.MaxBy(x => x.finish);
                    var db = last.attempt;
                    slowest = new
                    {
                        batchSeconds, batchOffsetMs = Stopwatch.GetElapsedTime(since, last.sent).TotalMilliseconds,
                        paymentMs = Stopwatch.GetElapsedTime(last.sent, last.returned).TotalMilliseconds,
                        queueSamples = db.QueueSamples, queueMs = db.QueueMs, transactionMs = db.TransactionMs,
                        commandMs = db.CommandMs, openMs = db.OpenMs, commands = db.Commands, rollbacks = db.Rollbacks,
                        deviceWaitMs = Stopwatch.GetElapsedTime(last.returned, last.timeline.Device).TotalMilliseconds,
                        deviceCheckMs = Stopwatch.GetElapsedTime(last.timeline.Device, last.timeline.CheckedDevice).TotalMilliseconds,
                        reportWaitMs = Stopwatch.GetElapsedTime(last.timeline.CheckedDevice, last.timeline.Report).TotalMilliseconds,
                        reportCheckMs = Stopwatch.GetElapsedTime(last.timeline.Report, last.finish).TotalMilliseconds,
                        gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
                        threads = ThreadPool.ThreadCount, pending = ThreadPool.PendingWorkItemCount
                    };
                }
                if (ms < 1000) await Task.Delay(TimeSpan.FromMilliseconds(1000 - ms));
            }
            await Reconcile(pay, counts);
            Check(log.Errors == 0 && log.Unknown == 0 && durations.Count > 0, "持续负载失败或停滞");
            durations.Sort();
            process.Refresh();
            await file.WriteLineAsync(JsonSerializer.Serialize(new
            {
                minute, seconds = start.Elapsed.TotalSeconds, batches = durations.Count, count = batch * 10, slowest,
                batchP95 = durations[(int)Math.Ceiling(0.95 * durations.Count) - 1], maxMs = durations[^1],
                cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                allocated = GC.GetTotalAllocatedBytes(true) - allocated, rss = process.WorkingSet64,
                managed = GC.GetTotalMemory(false), gc = Enumerable.Range(0, 3).Select(GC.CollectionCount),
                threads = ThreadPool.ThreadCount, pending = ThreadPool.PendingWorkItemCount,
                retries = log.Retries, errors = log.Errors, unknown = log.Unknown
            }));
            Console.WriteLine($"窗口 {minute} 分钟 {batch * 10} 笔");
        }
        await consumers.StopAsync();
        await writer.StopAsync();
        Check(log.Unknown == 0 && log.Errors == 0, "停止后发现消费错误");
        await file.WriteLineAsync(JsonSerializer.Serialize(new { completed = true, minutes, count = batch * 10 }));
    }
}
