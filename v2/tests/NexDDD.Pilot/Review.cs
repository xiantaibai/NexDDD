/// <summary>隔离模拟设备上的迟到回执与恢复核实，原处理者退出后才允许决策。</summary>
internal static class Review
{
    internal static async Task Run(string output)
    {
        using var writer = Payments.Create();
        await Payments.Initialize(writer);
        await writer.StartAsync();
        var pay = new Payments(writer);
        var message = await Faults.Interrupt("empty", async () =>
        {
            Check((await pay.Send(1, new PostPayment(1, "P", "M", "late", 100))).Balance == 300, "入账");
            return await pay.Notice("late", 1);
        });
        await Meter.Initialize();
        await Faults.Recover(message, VerifiedOutcome.NoEffect, []);
        Check(await Meter.Facts(message) == (1L, 0L), "仅指令");
        var retry = message with { MessageId = Guid.NewGuid() };
        await Faults.Interrupt("applied", async () =>
        {
            await pay.Publish(retry);
            return retry;
        });
        await writer.StopAsync();
        // 两次中断均已等待消费进程退出，写宿主停止。核实子进程不启动消息订阅。
        await Meter.Execute("""
            CREATE TABLE reviews(id uuid PRIMARY KEY, snapshot text UNIQUE, info text NOT NULL,
                reviewer text, decision text, decided_at timestamptz, result text, finished_at timestamptz)
            """);
        var id = Guid.NewGuid();
        using var session = ConsumerHost.Create();
        await using var scope = session.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
        using var tenant = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(1));
        var store = sp.GetProvider<IIdempotencyStore>();
        var key = ConsumptionKey.Create("device", sp.GetRequiredService<IOperationScope>().Key, retry);
        var record = await store.InspectAsync(key, default);
        Check(record is { Completed: false } &&
            record.Fingerprint == IdempotencyRule.Digest(retry.Topic, retry.Data.GetRawText()), "原快照");
        var review = new Evidence(id, retry, record!, new CreateInstruction(retry.Data.Deserialize<PaymentNotice>()!).BusinessKey,
            "operator", "isolated-meter", 73);
        await Meter.Execute("INSERT INTO reviews(id,snapshot,info) VALUES(@id,@key,@info)",
            ("id", id), ("key", record!.Key), ("info", JsonSerializer.Serialize(review)));
        Check(!await Decide(review, "alice", 1, record, store), "无回执时不得通过");
        Check(await store.InspectAsync(key, default) == record, "保留待核实");
        await Task.Delay(250);
        await Meter.Receive(retry);
        await Meter.Receive(message);
        foreach (var change in new[] { "amount=99", "fingerprint='changed'" })
        {
            // 仅在当前一次性测试表注入不一致，随后以原始指令和合成金额还原。
            await Meter.Execute("UPDATE meter_receipt SET " + change);
            var rejected = false;
            try { await Meter.Facts(retry); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("回执或指令不一致")) { rejected = true; }
            Check(rejected && !await Decide(review, "bob", 1, record, store), "冲突回执不得通过");
            await Meter.Execute("""
                UPDATE meter_receipt r SET amount=100, fingerprint=i."Fingerprint" FROM "Instruction" i
                WHERE r.instruction=i."Id"
                """);
        }
        Check(await Meter.Facts(retry) == (1L, 1L), "迟到和重复回执");
        await Launch(id, "decide", 75);
        Check(await store.InspectAsync(key, default) == record &&
            await State(id, "decision='Applied' AND result IS NULL"), "已核实但占位仍未完成");
        await Launch(id, "apply", 76);
        Check((await store.InspectAsync(key, default)) is { Completed: true } &&
            await State(id, "result IS NULL"), "已处理但无结果审计");
        await Launch(id, "reconcile", 0);
        Check(await State(id, "result='Matched' AND finished_at IS NOT NULL"), "重启补查审计");
        Check(await Meter.Facts(retry) == (1L, 1L) && await Meter.Execute("""SELECT count(*) FROM "Instruction" """) == 1,
            "未再次执行有效指令");
        Check(await pay.InScope(1, "cashier", async services =>
        {
            var db = services.GetRequiredService<TradingContext>();
            return (await db.Set<Account>().SingleAsync(a => a.Id == 1)).Balance == 300 &&
                (await db.Set<Ledger>().SingleAsync()).Balance == 300;
        }), "未再次入账");
        var events = JsonSerializer.Deserialize<JsonElement>(await Read(id, """
            SELECT jsonb_agg(jsonb_build_object('event',step,'at',at_time,'actor',evidence->>'actor')
                ORDER BY at_time)::text FROM recovery_audit WHERE evidence->>'id'=CAST(@id AS text)
            """));
        Check(events.GetArrayLength() == 7, "拒绝及冲突均应可查");
        var final = JsonSerializer.Deserialize<JsonElement>(await Read(id,
            "SELECT (to_jsonb(r)-'info')::text FROM reviews r WHERE id=@id"));
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            id, retry.TenantId, retry.MessageId, review.BusinessKey, review.Source, review.Operator, snapshot = record,
            events, final, instructions = 1, receipts = 1, ledger = 1, balance = 300,
            timeline = new[] { "registered-pending", "late-confirmed", "intent-exit75", "resolved-exit76", "matched-exit0" }
        }));
    }

    private static async Task Launch(Guid id, string phase, int expected)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var arg in new[] { typeof(Review).Assembly.Location, "review-child", id.ToString(), phase })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Check(child.ExitCode == expected, $"核实阶段 {phase} 退出码 {child.ExitCode}");
        }
        finally { if (!child.HasExited) child.Kill(true); }
    }

    private static async Task<bool> State(Guid id, string filter) =>
        await Meter.Execute("SELECT count(*) FROM reviews WHERE id=@id AND " + filter, ("id", id)) == 1;

    private static async Task<string> Read(Guid id, string sql)
    {
        await using var db = new NpgsqlConnection(ConsumerHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand(sql, db);
        query.Parameters.AddWithValue("id", id);
        return (string)(await query.ExecuteScalarAsync() ?? throw new InvalidOperationException("找不到核实记录"));
    }

    /// <summary>保存子进程退出后可重新加载的信封、原始执行者与核实依据。</summary>
    private sealed record Evidence(Guid Id, IntegrationEnvelope Message, ExecutionRecord Snapshot,
        string BusinessKey, string Operator, string Source, int ExitCode);

    /// <summary>仅为试点核实进程模拟超期，原处理者已退出且无重投。</summary>
    private sealed class Clock(DateTimeOffset after) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => after;
    }

    private static async Task<bool> Decide(Evidence review, string actor, long tenant, ExecutionRecord snapshot,
        IIdempotencyStore store)
    {
        async Task<bool> Reject(string reason)
        {
            await Meter.Record(JsonSerializer.Serialize(new { id = review.Id, actor, tenant, snapshot.Owner }), reason);
            return false;
        }
        if (actor == review.Operator) return await Reject("Self");
        if (tenant != review.Message.TenantId || actor is not ("alice" or "bob")) return await Reject("Denied");
        if (snapshot != review.Snapshot || await store.InspectAsync(snapshot.Key, default) != snapshot)
            return await Reject("Stale");
        try
        {
            if (await Meter.Facts(review.Message) != (1L, 1L)) return await Reject("Pending");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("回执或指令不一致"))
        {
            return await Reject("Mismatch");
        }
        var accepted = await Meter.Execute("""
            UPDATE reviews SET reviewer=@actor, decision='Applied', decided_at=now()
            WHERE id=@id AND snapshot=@key AND decision IS NULL RETURNING 1::bigint
            """, ("id", review.Id), ("key", snapshot.Key), ("actor", actor));
        return accepted == 1 || await Reject("Concurrent");
    }

    internal static async Task Restart(Guid id, string phase)
    {
        var review = JsonSerializer.Deserialize<Evidence>(await Read(id, "SELECT info FROM reviews WHERE id=@id"))!;
        var snapshot = review.Snapshot;
        var message = review.Message;
        using var session = ConsumerHost.Create(services =>
            services.AddSingleton<TimeProvider>(new Clock(snapshot.Until.AddSeconds(1))));
        await using var scope = session.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
        using var tenant = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(1));
        var store = sp.GetProvider<IIdempotencyStore>();
        Check(review.Id == id && message.TenantId == 1 && review.ExitCode == 73 && review.Source == "isolated-meter" &&
            snapshot.Key == ConsumptionKey.Create("device", sp.GetRequiredService<IOperationScope>().Key, message) &&
            snapshot.Fingerprint == IdempotencyRule.Digest(message.Topic, message.Data.GetRawText()) &&
            review.BusinessKey == new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!).BusinessKey,
            "核实来源、租户、业务键及快照绑定");
        var recovery = (IIdempotencyRecovery)store;
        var retention = TimeSpan.FromDays(7);
        if (phase == "decide")
        {
            var stale = snapshot with { Owner = "retired" };
            Check(!await Decide(review, review.Operator, 1, snapshot, store) &&
                !await Decide(review, "alice", 2, snapshot, store) && !await Decide(review, "alice", 1, stale, store) &&
                !await recovery.ResolveAsync(stale, VerifiedOutcome.Applied, retention), "拒绝自审、越权与过时快照");
            async Task<bool> Compete(string reviewer)
            {
                await using var entry = session.Services.CreateAsyncScope();
                return await Decide(review, reviewer, 1, snapshot, entry.ServiceProvider.GetProvider<IIdempotencyStore>());
            }
            var results = await Task.WhenAll(Compete("alice"), Compete("bob"));
            Check(results.Count(x => x) == 1, "并发决策只接受一次");
            Environment.Exit(75);
        }
        Check(await State(id, "decision='Applied' AND reviewer IN ('alice','bob') AND result IS NULL") &&
            await Meter.Facts(message) == (1L, 1L), "复核恢复依据");
        if (phase == "apply")
        {
            Check(await recovery.ResolveAsync(snapshot, VerifiedOutcome.Applied, retention), "应用持久核实决策");
            Environment.Exit(76);
        }
        var current = await store.InspectAsync(snapshot.Key, default);
        var matched = current is { Completed: true } && current.Owner == snapshot.Owner &&
            current.Fingerprint == snapshot.Fingerprint && current.Until == snapshot.Until.AddSeconds(1) + retention;
        Check(await Meter.Execute("""
            UPDATE reviews SET result=@result,finished_at=now() WHERE id=@id AND result IS NULL RETURNING 1::bigint
            """, ("id", id), ("result", matched ? "Matched" : "Manual")) == 1, "审计只补写一次");
        Check(matched, "无法确认，转人工，不得重做");
    }
}
