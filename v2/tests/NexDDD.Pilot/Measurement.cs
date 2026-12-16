/// <summary>统计完整支付、两组消费和模拟设备回执的串行耗时，记录数据库语句及整个宿主分配量。</summary>
internal static class Measurement
{
    internal static async Task<object> Run(Payments payments, Observer observer)
    {
        var noticeMs = new List<double>(120);
        var meterVerifyMs = new List<double>(120);
        async Task Execute(string number)
        {
            await payments.Send(1, new PostPayment(1, "P", "M", number, 1));
            var notice = Stopwatch.GetTimestamp();
            var message = await payments.Notice(number, 1);
            noticeMs.Add(Stopwatch.GetElapsedTime(notice).TotalMilliseconds);
            await observer.Wait(message, "device", ConsumptionResult.Success);
            await observer.Wait(message, "report", ConsumptionResult.Success);
            await Meter.Register(message);
            var verify = Stopwatch.GetTimestamp();
            Check(await Meter.Facts(message) == (1L, 1L), "模拟端核对");
            meterVerifyMs.Add(Stopwatch.GetElapsedTime(verify).TotalMilliseconds);
        }

        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        for (var i = 0; i < 10; i++) await Execute($"warm-{i:D4}");
        noticeMs.Clear();
        meterVerifyMs.Clear();
        await using var reset = new NpgsqlCommand("SELECT pg_stat_statements_reset()", db);
        await reset.ExecuteNonQueryAsync();
        var errors = observer.Errors;
        var samples = new List<double>(120);
        var start = GC.GetTotalAllocatedBytes(true);
        for (var round = 0; round < 3; round++)
        for (var i = 0; i < 40; i++)
        {
            var since = Stopwatch.GetTimestamp();
            await Execute($"measure-{round}-{i:D4}");
            samples.Add(Stopwatch.GetElapsedTime(since).TotalMilliseconds);
        }
        var allocated = GC.GetTotalAllocatedBytes(true) - start;
        await using var sql = new NpgsqlCommand("""
            SELECT sum(calls)::bigint FROM pg_stat_statements s JOIN pg_database d ON d.oid=s.dbid
            WHERE d.datname IN ('nexddd_test','nexddd_consumers') AND query NOT LIKE '%pg_stat_statements%'
            """, db);
        var calls = (long)(await sql.ExecuteScalarAsync())!;
        Check(calls > samples.Count && observer.Errors == errors, "统计异常或消费失败");
        var ordered = samples.Order().ToArray();
        double Percentile(double q) => ordered[(int)Math.Ceiling(ordered.Length * q) - 1];
        return new { concurrency = 1, rounds = 3, warmup = 10, count = samples.Count,
            p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
            sqlCalls = calls, allocatedBytes = allocated, errors = observer.Errors - errors, samplesMs = samples, noticeMs, meterVerifyMs };
    }
}
