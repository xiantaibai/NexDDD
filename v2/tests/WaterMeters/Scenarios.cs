using NexDDD.Provider.EntityFrameworkCore;

/// <summary>同一应用贯通收银、报表、两组投递、迟到回执与跨进程恢复。</summary>
static class Scenarios
{
    internal static async Task<object> Run(Client client, Dictionary<(long, long), decimal> opening)
    {
        var ledger = new List<Payment>();
        int conflicts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        async Task<decimal?[]> Race(params Charge[] requests)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = requests.Select(async request =>
            {
                await gate.Task;
                try { return (decimal?)await client.Pay(11, request, timeout.Token); }
                catch (IdempotencyException ex) when (ex.Status == ClaimStatus.Conflict)
                {
                    Interlocked.Increment(ref conflicts);
                    return null;
                }
            }).ToArray();
            Check(tasks.Length == 8, "同时释放八笔");
            gate.SetResult();
            return await Task.WhenAll(tasks);
        }
        var first = new Charge(701, "meter-100", 100);
        Check((await Race(Enumerable.Repeat(first, 8).ToArray())).All(x => x == 300), "同号同参");
        ledger.Add(new Payment(11, first, 300));
        var other = first with { Account = 801, Amount = 30 };
        Check(await client.Pay(22, other, timeout.Token) == 230, "跨租户同号");
        ledger.Add(new Payment(22, other, 230));
        var a = new Charge(702, "choice", 40);
        var b = a with { Account = 703, Amount = 50 };
        var changed = Enumerable.Range(0, 8).Select(i => i%2 == 0 ? a : b).ToArray();
        var results = await Race(changed);
        var winner = changed.Where((_, i) => results[i] != null).Distinct().Single();
        Check(conflicts == 4 && results.Where(x => x != null).All(x => x == 200 + winner.Amount), "冲突方无回执");
        ledger.Add(new Payment(11, winner, 200 + winner.Amount));
        foreach (var invalid in new[] { first with { Amount = 101 }, first with { Account = 703 } })
        {
            try { await client.Pay(11, invalid, timeout.Token); throw new Exception("接受换参"); }
            catch (IdempotencyException ex) when (ex.Status == ClaimStatus.Conflict) { }
        }
        var hot = Enumerable.Range(0, 8).Select(i => new Charge(704, $"hot-{i}", 1)).ToArray();
        var receipts = await Race(hot);
        Check(receipts.Max() == 208, "同账户八笔");
        ledger.AddRange(hot.Select((c, i) => new Payment(11, c, receipts[i]!.Value)));
        foreach (var c in new[] { new Charge(701, "later", 7), new Charge(702, "merchant-B", 12) })
            ledger.Add(new Payment(11, c, await client.Pay(11, c, timeout.Token)));
        Check(await client.Pay(11, first, timeout.Token) == 300, "当前 307，历史 300");
        Access.Revoked = true;
        try { await client.Pay(11, first, timeout.Token); throw new Exception("撤权后取得回执"); }
        catch (UnauthorizedAccessException) { }
        finally { Access.Revoked = false; }
        try { await client.Pay(11, new Charge(801, "foreign", 9), timeout.Token); throw new Exception("跨租户写入"); }
        catch (EntityNotFoundException) { }
        foreach (var p in ledger)
        {
            await Delivery.Wait(p.Tenant, p.Request.Payment, "device");
            await Delivery.Wait(p.Tenant, p.Request.Payment, "report");
            if (p.Tenant != 11 || p.Request.Payment is not ("meter-100" or "later"))
                await Book.Ack(p.Tenant, p.Request);
        }
        var views = new List<object>();
        foreach (var role in new[] { "auditor", "restricted" })
            views.Add(await StatementCheck(client, ledger, role));
        var recovered = await Review.Run(client, ledger.First(), false);
        var manual = await Review.Run(client, ledger.Single(x => x.Request.Payment == "later"), true);
        var facts = await Book.Reconcile(opening, ledger);
        return new { facts, views, conflicts, client.Processing, client.Unique, client.Unknown,
            revoked = true, crossTenantDenied = true, sameResponses = 8, recovered, manual };
    }

    private static Task<object> StatementCheck(Client client, List<Payment> ledger, string role) =>
        client.Scope<object>(11, role, async sp =>
        {
            var report = sp.GetRequiredService<Statement>();
            var subset = ledger.Where(x => x.Tenant == 11 && (role == "auditor" || x.Request.Account != 702)).ToArray();
            var filtered = report.Filter(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), 1);
            var sorted = report.Rows(filtered, "amount");
            var sql = Commands.Value = [];
            var page = await sorted.ToPageAsync(1, 3);
            Check(page.Total == subset.Length && sql.Count == 2, "分页 SQL");
            var all = page.Items.ToList();
            for (var n = 2; all.Count < subset.Length; n++)
            {
                sql.Clear();
                var slice = await sorted.ToSliceAsync(n, 3);
                Check(sql.Count == 1 && slice.Items.Count > 0, "分段 SQL");
                all.AddRange(slice.Items);
                Check(slice.HasMore == (all.Count < subset.Length), "分段尾页");
            }
            sql.Clear();
            var export = new List<Line>();
            await foreach (var item in sorted.AsAsyncEnumerable()) export.Add(item);
            Check(sql.Count == 1 && all.SequenceEqual(export) && all.SequenceEqual(subset
                .OrderByDescending(x => x.Request.Amount).ThenBy(x => x.Request.Payment, StringComparer.Ordinal)
                .Select(x => new Line(x.Request.Payment, x.Request.Account, x.Request.Amount))), "受限导出");
            sql.Clear();
            var total = await filtered.SumAsync(x => x.Amount);
            Check(total == subset.Sum(x => x.Request.Amount) && sql.Count == 1 &&
                sql[0].Contains("sum(", StringComparison.OrdinalIgnoreCase), "SQL 汇总");
            try { report.Rows(filtered, "private"); throw new Exception("未知排序"); }
            catch (ArgumentException) { }
            Commands.Value = null;
            return new { role, page.Total, totalAmount = total, pageSql = 2, sliceSql = 1, exportSql = 1, sumSql = 1 };
        });
}
