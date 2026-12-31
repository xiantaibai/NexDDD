/// <summary>在独立消息服务停机期间按发件箱余量接收入账，验证并行发送失败后仍能按原号交付。</summary>
internal static class BrokerDrill
{
    /// <summary>只读取当前隔离库的发件箱总行数和未确认行数，避免把内存发送完成当作代理确认。</summary>
    /// <param name="db">不参与业务事务的独立连接。</param>
    /// <returns>登记总量和仍需投递的记录数，包括计划重投及发送失败。</returns>
    private static async Task<(int Total, int Pending)> Read(NpgsqlConnection db)
    {
        await using var query = new NpgsqlCommand("""
            SELECT count(*)::int, count(*) FILTER (WHERE "StatusName" IS DISTINCT FROM 'Succeeded')::int
            FROM cap.published
            """, db);
        await using var rows = await query.ExecuteReaderAsync();
        Check(await rows.ReadAsync(), "发件箱统计无结果");
        return (rows.GetInt32(0), rows.GetInt32(1));
    }

    /// <summary>等待指定数量的发布记录全部获得确认，超过期限则保留未完成的测试结果。</summary>
    /// <param name="db">独立核对连接。</param>
    /// <param name="expected">应当存在且只存在的发布记录数。</param>
    /// <returns>全部成功且没有残留时返回。</returns>
    private static async Task Drain(NpgsqlConnection db, int expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (await Read(db) != (expected, 0)) await Task.Delay(100, deadline.Token);
    }

    /// <summary>通知本地容器脚本开始一次状态切换，并等待其确认执行结束。</summary>
    /// <param name="directory">由本次试点的容器脚本新建的信号目录。</param>
    /// <param name="request">请求停止或恢复代理的标记名。</param>
    /// <param name="response">容器状态切换成功后才会创建的文件名。</param>
    /// <returns>脚本失败或超过期限时中止试点，避免误用未中断的消息服务。</returns>
    private static async Task Switch(string directory, string request, string response)
    {
        await File.WriteAllTextAsync(Path.Combine(directory, request), "");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!File.Exists(Path.Combine(directory, response))) await Task.Delay(100, deadline.Token);
    }

    /// <summary>预热并清空发件箱，在代理离线时按八笔一批限制积压，恢复后重交未准入的原订单。</summary>
    /// <param name="output">未使用的结果文件名。</param>
    /// <param name="directory">用于与脚本握手的临时目录。</param>
    /// <returns>两个消费组、持久余额及全部发布记录一致后输出证据，异常时不写完成标志。</returns>
    internal static async Task Run(string output, string directory)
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
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        var counts = new Dictionary<long, int>();
        var orders = Enumerable.Range(0, 25).Select(i => new PostPayment(101 + i, "P", "M", $"broker-{i}", 1)).ToArray();
        const int limit = 16;
        var admission = new OutboxAdmission(limit);
        // 每批并行提交前都走交易示例的同一个准入实例，未准入的订单留在驱动端等待重新提交。
        async Task<bool> Submit(PostPayment[] batch)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await admission.TrySubmitAsync(batch.Length, async ct =>
            {
                var receipts = await Task.WhenAll(batch.Select(x => pay.Post(1, x, ct)));
                foreach (var (order, receipt) in batch.Zip(receipts))
                {
                    Check(receipt.PaymentNo == order.PaymentNo && receipt.Balance == 201, "中断期间入账回执");
                    counts.Add(order.AccountId, 1);
                }
            }, deadline.Token);
        }
        Check(await Submit(orders[..1]), "预热批次被拒绝");
        await Soak.Verify(log, orders[0].PaymentNo, orders[0].AccountId);
        await Drain(db, 1);
        await Switch(directory, "ready", "offline");
        var offline = Stopwatch.GetTimestamp();
        var backlog = new List<int>();
        var paused = 0;
        foreach (var batch in orders.Skip(1).Chunk(8))
        {
            if (!await Submit(batch)) paused += batch.Length;
            backlog.Add((await Read(db)).Pending);
        }
        Check(backlog.SequenceEqual([8, 16, 16]) && paused == 8 && await Read(db) == (17, 16), "离线准入上限");
        await Soak.Reconcile(pay, counts);
        // 让并行发送的即时重试和后台重扫都实际遇到停机，避免只验证一次很短的连接抖动。
        await Task.Delay(TimeSpan.FromSeconds(6));
        await using var retries = new NpgsqlCommand("""
            SELECT count(*) FROM cap.published WHERE "Retries" > 0 AND "StatusName" IS DISTINCT FROM 'Succeeded'
            """, db);
        var retried = (long)(await retries.ExecuteScalarAsync())!;
        var offlineMs = Stopwatch.GetElapsedTime(offline).TotalMilliseconds;
        await file.WriteLineAsync(JsonSerializer.Serialize(new { offline = true, backlog, limit, paused, offlineMs, retried }));
        Check(retried == 16 && await Read(db) == (17, 16), "消息未实际经历发送故障");
        await Switch(directory, "resume", "online");
        var start = Stopwatch.GetTimestamp();
        await Task.WhenAll(orders[1..17].Select(x => Soak.Verify(log, x.PaymentNo, x.AccountId)));
        await Drain(db, 17);
        var recoveryMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Check(await Submit(orders[17..]), "代理恢复后仍未准入");
        await Task.WhenAll(orders[17..].Select(x => Soak.Verify(log, x.PaymentNo, x.AccountId)));
        await Drain(db, orders.Length);
        await Soak.Reconcile(pay, counts);
        await consumers.StopAsync();
        await writer.StopAsync();
        var after = await Read(db);
        Check(log.Unknown == 0 && log.Errors == 0 && after == (25, 0), "恢复后仍有未决或重复发布");
        await file.WriteLineAsync(JsonSerializer.Serialize(new { completed = true, count = counts.Count,
            recoveryMs, published = after.Total, pending = after.Pending, errors = log.Errors, unknown = log.Unknown }));
    }
}
