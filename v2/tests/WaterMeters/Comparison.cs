using NexDDD.UnitOfWork;

/// <summary>完整保留每次尝试，包括失败、超时及拒绝。等待时间从准入之前开始。</summary>
sealed class Sample
{
    public required Charge Request { get; init; }
    public string Status { get; set; } = "failed";
    public string? Error { get; set; }
    public decimal Receipt { get; set; }
    public int Rollbacks { get; set; }
    public int VersionRetries { get; set; }
    public double Queue { get; set; }
    public double Transaction { get; set; }
    public double Commit { get; set; }
    public double Returned { get; set; }
    public double Device { get; set; }
    public double Report { get; set; }
    public double Ack { get; set; }
    public double SimulatedWrite { get; set; }
    public double Verify { get; set; }
    public double End { get; set; }
}

/// <summary>相同应用、输入与验收方式下交替运行无限流和每账户一个写入两组。每轮清空隔离测试表。</summary>
static class Comparison
{
    private static async Task<Sample> Execute(Client client, AccountGate? gate, Charge request)
    {
        var sample = new Sample { Request = request };
        var attempt = new Attempt();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var start = Stopwatch.GetTimestamp();
        double Ms(long tick) => Stopwatch.GetElapsedTime(start, tick).TotalMilliseconds;
        double Now() => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        try
        {
            using (gate == null ? null : await gate.Enter((11, request.Account), TimeSpan.FromSeconds(30), timeout.Token))
            {
                sample.Queue = gate == null ? 0 : Now();
                sample.Receipt = await client.Pay(11, request, timeout.Token, attempt: attempt);
            }
            sample.Returned = Now();
            Check(attempt.Committed > start && attempt.Outcome == TransactionOutcome.Committed, "充值事务未提交");
            sample.Commit = Ms(attempt.Committed);
            sample.Device = Ms(await Delivery.Wait(11, request.Payment, "device"));
            var write = Now();
            await Book.Ack(11, request);
            sample.Ack = Now();
            sample.SimulatedWrite = sample.Ack - write;
            sample.Report = Ms(await Delivery.Wait(11, request.Payment, "report"));
            var verify = Now();
            Check(await Book.Matches(new Payment(11, request, sample.Receipt)), "模拟设备结果");
            sample.Verify = Now() - verify;
            sample.Status = "success";
        }
        catch (Exception error)
        {
            sample.Error = error.GetType().Name;
            sample.Status = error switch
            {
                QueueFullException => "rejected",
                TimeoutException when attempt.Calls == 0 => "rejected",
                CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain } => "unknown",
                OperationCanceledException when attempt.Outcome == TransactionOutcome.Unknown => "unknown",
                OperationCanceledException => "canceled",
                _ => "failed"
            };
            if (attempt.Calls == 0 && gate != null) sample.Queue = Now();
        }
        sample.End = Now();
        sample.Transaction = attempt.TransactionMs;
        sample.Rollbacks = attempt.Rollbacks;
        // 仅 IConcurrencyRetry 可重新进入本请求的命令处理器，且只处理确认回滚的版本冲突。
        sample.VersionRetries = Math.Max(0, attempt.Calls - 1);
        return sample;
    }

    private static async Task<long> SqlCount() => (long)(await Book.Sql("""
        SELECT sum(calls)::bigint FROM pg_stat_statements s JOIN pg_database d ON d.oid=s.dbid
        WHERE d.datname=current_database() AND query NOT LIKE '%pg_stat_statements%'
        """))!;

    private static async Task RunRound(Client client, string output, string shape, int width,
        int round, string strategy, int count)
    {
        // 仅限刚由本次进程创建的试验库，等前一轮 CAP 全部成功后才开始。
        await Book.Sql("""
            TRUNCATE "Posting","MeterAccount","Projection","NexExecutions",meter_ack,cap.published,cap.received
            """);
        Delivery.Clear();
        await Book.Seed(client, 11, Enumerable.Range(701, 33).Select(x => (long)x).ToArray());
        var initial = await Book.Balances();
        Check(initial.Count == 33 && initial.Values.All(x => x == 200), "期初余额");
        var samples = new List<Sample>(count);
        var gate = strategy == "B" ? new AccountGate(31) : null;
        var inputs = Enumerable.Range(0, count).Select(i =>
        {
            var account = shape switch
            {
                "hot" => 701,
                "mixed" => i % 2 == 0 ? 701 : 702 + i / 2 % 32,
                _ => 702 + i % 32
            };
            return new Charge(account, $"{shape}-{width:D2}-{round}-{i:D4}", 1);
        }).ToArray();
        await Book.Sql("SELECT pg_stat_statements_reset()");
        var before = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        foreach (var batch in inputs.Chunk(width))
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = batch.Select(async request =>
            {
                await release.Task;
                return await Execute(client, gate, request);
            }).ToArray();
            release.SetResult();
            samples.AddRange(await Task.WhenAll(tasks));
            if (samples.Any(x => x.Status != "success")) break;
        }
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        var sql = await SqlCount();
        var valid = false;
        var verifyRound = Stopwatch.StartNew();
        try
        {
            var bad = samples.FirstOrDefault(x => x.Status != "success");
            Check(bad == null, $"存在失败 {bad?.Status} {bad?.Error}");
            Check((gate?.Count ?? 0) == 0 && samples.Count == count, "空闲许可及请求数");
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (!(bool)(await Book.Sql("""
                SELECT (SELECT count(*) FROM cap.published WHERE "StatusName"='Succeeded')=$1 AND
                    (SELECT count(*) FROM cap.received WHERE "StatusName"='Succeeded')>=2*$1 AND
                    NOT EXISTS (SELECT FROM cap.received WHERE "StatusName"<>'Succeeded')
                """, count))!)
                await Task.Delay(50, drain.Token);
            var rows = samples.Select(s => new Payment(11, s.Request, s.Receipt)).ToList();
            Check((await Book.Reconcile(initial, rows)).Count == count, "逐笔独立验证");
            valid = true;
        }
        finally
        {
            var batchVerifyMs = verifyRound.Elapsed.TotalMilliseconds;
            var checkSql = await SqlCount() - sql;
            await File.AppendAllTextAsync(output, JsonSerializer.Serialize(new
            {
                shape, width, strategy, round, count, elapsed, allocated, sql, checkSql, batchVerifyMs, valid, samples
            }) + "\n");
            Console.WriteLine($"对照 {shape} {width} {strategy} 第{round}轮 {samples.Count} 笔 {elapsed:F0} ms 核对 {valid}");
        }
    }

    internal static async Task Run(string output, bool smoke)
    {
        using var host = Create(new Timing());
        var client = new Client(host);
        await Book.Init(client);
        await Start(host);
        await using (File.Open(output, FileMode.CreateNew, FileAccess.Write)) { }
        int index = 0;
        foreach (var shape in new[] { "spread", "hot", "mixed" })
        foreach (var width in new[] { 1, 8, 32 })
        {
            if ((smoke || shape == "mixed") && width != 32) continue;
            for (int round = 0; round <= (smoke ? 1 : 3); round++)
            foreach (var mode in (index + round) % 2 == 0 ? new[] { "A", "B" } : new[] { "B", "A" })
                await RunRound(client, output, shape, width, round, mode,
                    round == 0 ? Math.Max(10, width) : smoke ? width : 334);
            index++;
        }
        await host.StopAsync();
    }
}
