using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>从同一单调时钟记录每个交易及消费事务的提交回调，数据库回滚按请求分别计数。</summary>
internal sealed class Profiles : DbTransactionInterceptor
{
    private readonly ConcurrentDictionary<string, long> _commit = new();
    private readonly ConcurrentDictionary<string, long> _device = new();
    private readonly ConcurrentDictionary<string, long> _report = new();
    private readonly AsyncLocal<Counter?> _active = new();

    /// <summary>在当前请求的完整重试链中累计数据库回滚数。</summary>
    private sealed class Counter
    {
        public int Retries;
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken ct = default)
    {
        if (data.Context is TradingContext && _active.Value is { } current) current.Retries++;
        return Task.CompletedTask;
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken ct = default)
    {
        var now = Stopwatch.GetTimestamp();
        if (data.Context is TradingContext trading)
            foreach (var row in trading.ChangeTracker.Entries<Ledger>())
                _commit.TryAdd(row.Entity.PaymentNo, now);
        if (data.Context is ConsumerDb consumer)
        {
            foreach (var row in consumer.ChangeTracker.Entries<Instruction>())
                _device.TryAdd(row.Entity.BusinessKey, now);
            foreach (var row in consumer.ChangeTracker.Entries<Report>())
                _report.TryAdd(row.Entity.BusinessKey, now);
        }
        return Task.CompletedTask;
    }

    /// <summary>记录单笔入账、投递和回执的阶段耗时，核实两个消费组实际完成。任一步超时或不符都中止计量。</summary>
    /// <param name="pay">交易写入宿主。</param>
    /// <param name="log">等待两个消费组完成的观察器。</param>
    /// <param name="writes">只在入账期间归集当前调用链的等待和数据库事件。</param>
    /// <param name="number">本轮唯一的合成付款号。</param>
    /// <param name="account">被修改的测试账户。</param>
    /// <param name="released">分散账户对照时整批共用的放行时刻。常规计量保留原有逐笔起点。</param>
    /// <param name="admission">待测的实例入口，只覆盖入账，不得在等待消息时占用处理名额。</param>
    /// <returns>供离线校验和计算分位数的单次观测。</returns>
    private async Task<object> Sample(Payments pay, DeliveryLog log, WriteTiming writes, string number, long account,
        long? released = null, PaymentAdmission? admission = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var counter = new Counter();
        _active.Value = counter;
        var write = writes.Start();
        var scheduled = Stopwatch.GetTimestamp();
        var start = released ?? scheduled;
        // 将同一请求的各个完成时间换算成相对起点的毫秒数。
        double Ms(long stamp) => Stopwatch.GetElapsedTime(start, stamp).TotalMilliseconds;
        Receipt result;
        double admitted, posted;
        using (var slot = admission == null ? null : await admission.EnterAsync(2000, timeout.Token))
        {
            Check(admission == null || slot != null, "对照请求被拒绝，不能用未完成的交易计算吞吐");
            admitted = admission == null ? Ms(scheduled) : Ms(Stopwatch.GetTimestamp());
            result = await pay.Post(1, new PostPayment(account, "P", "M", number, 1), timeout.Token);
            posted = Ms(Stopwatch.GetTimestamp());
        }
        var returned = Ms(Stopwatch.GetTimestamp());
        writes.Finish();
        _active.Value = null;
        Check(write.QueueSamples > 0 && write.FirstPermit >= start, "入账缺少排队观测");
        Check(result.PaymentNo == number, "支付号");
        var message = await log.Wait(1, number, "device");
        var sending = Stopwatch.GetTimestamp();
        await Meter.Register(message);
        var arrived = Stopwatch.GetTimestamp();
        var reportMessage = await log.Wait(1, number, "report");
        var checking = Stopwatch.GetTimestamp();
        var command = new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!);
        Check(message.MessageId == reportMessage.MessageId && command.Payment == new PaymentNotice(number, account, 1, false)
            && await Meter.Facts(message) == (1L, 1L), "模拟端逐笔核对");
        await Concurrency.AssertReport(message);
        var finish = Stopwatch.GetTimestamp();
        return new
        {
            number, account, commit = Ms(_commit[number]), returned,
            scheduled = Ms(scheduled), admitted, posted, opens = write.Opens, openMs = write.OpenMs,
            commandCount = write.Commands, outsideMs = write.BeforeTransactionMs, commitMs = write.CommitMs,
            flushMs = write.FlushMs, flushSamples = write.FlushSamples,
            queue = write.QueueMs, permit = Ms(write.FirstPermit), queueSamples = write.QueueSamples,
            transaction = write.TransactionMs, commands = write.CommandMs,
            device = Ms(_device[command.BusinessKey]), report = Ms(_report[command.BusinessKey]),
            receipt = Ms(arrived), meterWrite = Stopwatch.GetElapsedTime(sending, arrived).TotalMilliseconds,
            verify = Stopwatch.GetElapsedTime(checking, finish).TotalMilliseconds, end = Ms(finish), retries = counter.Retries
        };
    }

    /// <summary>按数据库实际执行语句分类，包含两个数据库的后台活动，不把语句条数解释为网络往返。</summary>
    /// <param name="db">当前隔离交易库的统计连接。</param>
    /// <returns>从上次清零到当前的各类语句数，缺少统计扩展时失败。</returns>
    internal static async Task<Dictionary<string, long>> Calls(NpgsqlConnection db)
    {
        await using var sql = new NpgsqlCommand("""
            SELECT query, calls FROM pg_stat_statements s JOIN pg_database d ON d.oid=s.dbid
            WHERE d.datname IN ('nexddd_test','nexddd_consumers') AND query NOT LIKE '%pg_stat_statements%'
            """, db);
        var counts = new Dictionary<string, long> { ["background"] = 0, ["unattributed"] = 0 };
        await using var reader = await sql.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var query = reader.GetString(0).Replace("\"", "").ToLowerInvariant().TrimStart();
            var type = query switch
            {
                _ when query.StartsWith("select coalesce(sum(case") || query.StartsWith("select count(*) from report") => "verification",
                _ when query.StartsWith("insert into meter_receipt") => "meter",
                _ when query.StartsWith("begin") || query.StartsWith("commit") || query.StartsWith("rollback") ||
                    query.StartsWith("savepoint") || query.StartsWith("release savepoint") => "transaction",
                _ when query.Contains("cap.lock") || query.StartsWith("delete from cap.") => "background",
                _ when query.Contains("cap.") => "messaging",
                _ when query.Contains("nexexecutions") || query.Contains("audit") && !query.Contains("ledger") => "framework",
                _ when query.Contains("instruction") || query.Contains("report") => "consumers",
                _ when query.Contains("ledger") || query.Contains("account") => "business",
                _ => "unattributed"
            };
            counts[type] = counts.GetValueOrDefault(type) + reader.GetInt64(1);
        }
        return counts;
    }

    /// <summary>每批同时放行三十二个不同账户。各档轮换先后顺序，保留全部慢批次与资源采样，停机后写入对账结果。</summary>
    /// <param name="output">新建的逐批记录文件，不允许覆盖历史样本。</param>
    /// <param name="pay">已建立授权范围的入账入口。</param>
    /// <param name="log">两个真实消费组的投递观察器。</param>
    /// <param name="writes">只收集当前入账调用链上的数据库事件。</param>
    /// <param name="writer">运行中的写入宿主，完成对账后停机。</param>
    /// <param name="consumers">运行中的消费宿主，核实最后一批后停机。</param>
    /// <returns>全部批次及最终对账成功后结束，拒绝、未决或超时都中断验收。</returns>
    private async Task Spread(string output, Payments pay, DeliveryLog log, WriteTiming writes, IHost writer, IHost consumers)
    {
        await using var file = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        using var runtime = new RuntimeWindow();
        const int rounds = 48;
        var parallelSend = writer.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DotNetCore.CAP.CapOptions>>()
            .Value.EnablePublishParallelSend;
        // 零表示直接进入命令管线，其余各档与交易 API 共用实际入口许可实现。
        int[] limits = [0, 12, 16, 24];
        var batches = 0;
        for (int round = 0; round <= rounds; round++)
        {
            for (int offset = 0; offset < limits.Length; offset++)
            {
                var limit = limits[(round + offset) % limits.Length];
                using var admission = limit == 0 ? null : new PaymentAdmission(limit);
                var gate = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var jobs = Enumerable.Range(0, 32).Select(async index =>
                {
                    var released = await gate.Task;
                    return await Sample(pay, log, writes, $"spread-{round}-{limit}-{index}", 102 + index, released, admission);
                }).ToArray();
                runtime.Begin();
                var pause = GC.GetTotalPauseDuration();
                gate.SetResult(Stopwatch.GetTimestamp());
                var samples = await Task.WhenAll(jobs);
                var gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
                var resources = runtime.End();
                Check(log.Errors == 0 && log.Unknown == 0, "分散入账出现消费错误或未决");
                batches++;
                await file.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    round, offset, limit, samples, gcPauseMs, resources, retries = log.Retries
                }));
            }
            if (round % 8 == 0) Console.WriteLine($"窗口 {round} 轮，共 {batches * 32} 笔分散入账");
        }
        await Soak.Reconcile(pay, Enumerable.Range(102, 32).ToDictionary(x => (long)x, _ => batches));
        await consumers.StopAsync();
        await writer.StopAsync();
        Check(log.Unknown == 0 && log.Errors == 0, "停机后出现未决或失败消息");
        await file.WriteLineAsync(JsonSerializer.Serialize(new
        {
            completed = true, parallelSend, rounds, count = batches * 32, errors = log.Errors, unknown = log.Unknown, retries = log.Retries
        }));
    }

    /// <summary>按并发度分别采集分散和热点账户的交易样本，同时核对投递及数据库统计。</summary>
    /// <param name="output">保存每轮原始记录的隔离文件。</param>
    /// <param name="mode">常规矩阵、冒烟测试或两种发送方式的分散账户专项，由程序入口校验。</param>
    /// <returns>全部轮次正常完成并停机后结束，有未决消费则抛错。</returns>
    internal static async Task Run(string output, string mode)
    {
        var smoke = mode == "metrics-smoke";
        var spread = mode is "spread" or "spread-serial";
        var timing = new Profiles();
        using var writes = new WriteTiming(includeQueue: true, includeFlush: spread);
        using var process = Process.GetCurrentProcess();
        var log = new DeliveryLog();
        using var writer = Payments.CreateBatch(timing, serialPublish: mode == "spread-serial");
        using var consumers = ConsumerHost.Create(log.Register, timing);
        await Payments.Initialize(writer, batch: true);
        await writer.StartAsync();
        await ConsumerHost.InitializeAsync(consumers);
        await Meter.Initialize();
        var pay = new Payments(writer);
        if (spread)
        {
            await timing.Spread(output, pay, log, writes, writer, consumers);
            return;
        }
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        var rounds = new List<object>();
        foreach (var hot in new[] { false, true })
        foreach (var width in new[] { 1, 8, 32 })
        {
            if (smoke && width != 32) continue;
            var warmup = smoke ? 2 : Math.Max(width, 10);
            for (var round = 0; round <= (smoke ? 1 : 3); round++)
            {
                var count = round == 0 ? warmup : smoke ? width : 334;
                var prefix = $"m8-{hot}-{width}-{round}-";
                await using var reset = new NpgsqlCommand("SELECT pg_stat_statements_reset()", db);
                await reset.ExecuteNonQueryAsync();
                var samples = new List<object>(count);
                var before = GC.GetTotalAllocatedBytes(true);
                var retries = log.Retries;
                var cpu = process.TotalProcessorTime;
                var start = Stopwatch.GetTimestamp();
                foreach (var batch in Enumerable.Range(0, count).Chunk(width))
                {
                    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var jobs = batch.Select(async i =>
                    {
                        await gate.Task;
                        return await timing.Sample(pay, log, writes, prefix + i.ToString("D4"), hot ? 101 : 102 + i % 32);
                    }).ToArray();
                    gate.SetResult();
                    samples.AddRange(await Task.WhenAll(jobs));
                }
                var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(true) - before;
                var sql = await Calls(db);
                Check(log.Errors == 0 && log.Unknown == 0, "意外失败或未决，停止计量");
                if (round == 0) continue;
                // 扫描 CAP 内容只用于验收。每轮单独探测一次，不把扫描成本算进主链吞吐。
                var probe = Stopwatch.GetTimestamp();
                var notice = await pay.Notice(prefix + "0000", 1);
                var noticeMs = Stopwatch.GetElapsedTime(probe).TotalMilliseconds;
                Check(notice.MessageId == (await log.Wait(1, prefix + "0000", "device")).MessageId, "CAP 通知核对");
                rounds.Add(new { hot, width, warmup, round, elapsedMs, cpuMs, allocated, sql, samples, noticeMs,
                    deliveryRetries = log.Retries - retries, unknown = log.Unknown, errors = log.Errors });
                await File.WriteAllTextAsync(output, JsonSerializer.Serialize(rounds));
                Console.WriteLine($"计量 {prefix} {count} 笔 {elapsedMs:F0} ms {JsonSerializer.Serialize(sql)}");
            }
        }
        await consumers.StopAsync();
        await writer.StopAsync();
        Check(log.Errors == 0 && log.Unknown == 0, "停止时存在未决");
    }
}
