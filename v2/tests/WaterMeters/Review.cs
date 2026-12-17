/// <summary>用新的操作系统进程模拟设备登记失联、人工核实和补查。只传递合成业务编号。</summary>
static class Processes
{
    internal static async Task Launch(int expected, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        info.ArgumentList.Add(typeof(Processes).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var child = Process.Start(info)!;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(100));
            Check(child.ExitCode == expected, $"子进程 {args[0]} 退出 {child.ExitCode}");
        }
        finally { if (!child.HasExited) child.Kill(true); }
    }
}

/// <summary>在指令登记后为模拟设备确认单独占位。核实进程只能比对原始凭证与快照，不再发出设备操作。</summary>
static class Review
{
    /// <summary>由首次设备核验进程持久化的事实和占位，跨重启关联核实编号。</summary>
    private sealed record Evidence(Guid Id, Payment Original, ExecutionRecord Claim, string Operator);

    internal static async Task CreatePending(Client client, Guid id, Payment p)
    {
        Check(!await Book.Matches(p), "不得已有回执");
        var claim = await client.Scope(p.Tenant, "delivery", async sp =>
        {
            var key = Key(p, sp);
            var row = new ExecutionRecord(key, Guid.NewGuid().ToString("N"), p.Request.Fingerprint,
                DateTimeOffset.UtcNow.AddSeconds(1), false);
            var store = sp.GetProvider<IIdempotencyStore>();
            Check(await store.ClaimAsync(row, false, default) == ClaimStatus.Acquired, "仅首次确认占位");
            return await store.InspectAsync(key, default);
        });
        var data = new Evidence(id, p, claim!, "operator");
        await Book.Sql("INSERT INTO meter_review(id,tenant,payment,evidence) VALUES ($1,$2,$3,$4)",
            id, p.Tenant, p.Request.Payment, JsonSerializer.Serialize(data));
    }

    private static string Key(Payment p, IServiceProvider sp) =>
        new IdempotencyRule("meter.ack", p.Request.Payment, p.Request.Fingerprint)
            .Key(sp.GetRequiredService<IOperationScope>().Key);

    private static async Task<Evidence> Load(Guid id) => JsonSerializer.Deserialize<Evidence>(
        (string)(await Book.Sql("SELECT evidence FROM meter_review WHERE id=$1", id))!)!;

    internal static async Task<string> Step(Client client, Guid id, string phase)
    {
        var data = await Load(id);
        var p = data.Original;
        var claim = data.Claim;
        return await client.Scope(p.Tenant, "delivery", async sp =>
        {
            var store = sp.GetProvider<IIdempotencyStore>();
            var current = await store.InspectAsync(claim.Key, default);
            Check(data.Id == id && data.Operator != "checker" && p.Tenant == 11 && claim.Key == Key(p, sp)
                && p.Request.Fingerprint == claim.Fingerprint, "设备核实来源或租户");
            if (!await Book.Matches(p))
            {
                if ((long)(await Book.Sql("SELECT count(*) FROM meter_ack WHERE tenant=$1 AND payment=$2",
                    p.Tenant, p.Request.Payment))! == 0) return "Pending";
                await Book.Sql("UPDATE meter_review SET result='Manual' WHERE id=$1 AND result IS NULL", id);
                return "Manual";
            }
            if (phase == "decide")
            {
                Check(current == claim && (int?)await Book.Sql("""
                    UPDATE meter_review SET reviewer='checker',verdict='Applied'
                    WHERE id=$1 AND verdict IS NULL AND result IS NULL RETURNING 1
                    """, id) == 1, "唯一核实决策");
                Environment.Exit(75);
            }
            Check((bool)(await Book.Sql("""
                SELECT EXISTS(SELECT FROM meter_review WHERE id=$1 AND tenant=$2 AND payment=$3 AND
                    reviewer='checker' AND verdict='Applied' AND result IS NULL)
                """, id, p.Tenant, p.Request.Payment))!, "需要持久决策");
            if (phase == "apply")
            {
                Check(current == claim && claim.Until <= DateTimeOffset.UtcNow &&
                    await ((IIdempotencyRecovery)store).ResolveAsync(claim, VerifiedOutcome.Applied, TimeSpan.FromDays(7)),
                    "按原始快照更新确认占位");
                Environment.Exit(76);
            }
            Check(phase == "audit", "未知核实动作");
            var status = current is { Completed: true } && current.Owner == claim.Owner &&
                current.Fingerprint == claim.Fingerprint ? "Matched" : "Manual";
            Check((int?)await Book.Sql("UPDATE meter_review SET result=$2 WHERE id=$1 AND result IS NULL RETURNING 1",
                id, status) == 1, "只补结果审计");
            return status;
        });
    }

    internal static async Task<object> Run(Client client, Payment p, bool conflict)
    {
        var id = Guid.NewGuid();
        await Processes.Launch(73, "pending", id.ToString(), JsonSerializer.Serialize(p));
        var data = await Load(id);
        async Task<bool> Completed() => await client.Scope(p.Tenant, "delivery", async sp =>
            (await sp.GetProvider<IIdempotencyStore>().InspectAsync(data.Claim.Key, default))!.Completed);
        if (data.Claim.Until > DateTimeOffset.UtcNow)
            await Task.Delay(data.Claim.Until - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100));
        Check(await Step(client, id, "inspect") == "Pending" && !await Completed(), "超时无回执仍待核实");
        await Book.Ack(p.Tenant, p.Request);
        await Book.Ack(p.Tenant, p.Request);
        if (conflict)
        {
            await Book.Sql("UPDATE meter_ack SET amount=amount+1 WHERE tenant=$1 AND payment=$2", p.Tenant, p.Request.Payment);
            Check(await Step(client, id, "inspect") == "Manual" && !await Completed(), "冲突禁止恢复");
            // 仅还原注入的模拟端错误值，已转人工的占位和审计保持原状。
            await Book.Sql("UPDATE meter_ack SET amount=$3 WHERE tenant=$1 AND payment=$2", p.Tenant, p.Request.Payment, p.Request.Amount);
            return new { id, status = "Manual", completed = false, injected = true };
        }
        await Processes.Launch(75, "decide", id.ToString());
        Check(!await Completed() && (bool)(await Book.Sql(
            "SELECT verdict='Applied' AND result IS NULL FROM meter_review WHERE id=$1", id))!, "核实后中断");
        await Processes.Launch(76, "apply", id.ToString());
        Check(await Completed() && (bool)(await Book.Sql("SELECT result IS NULL FROM meter_review WHERE id=$1", id))!,
            "占位后中断");
        await Processes.Launch(0, "audit", id.ToString());
        Check((string?)await Book.Sql("SELECT result FROM meter_review WHERE id=$1", id) == "Matched", "重启补查");
        return new { id, status = "Matched", completed = true, exits = new[] { 73, 75, 76, 0 } };
    }
}
