using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NexDDD.Provider.EntityFrameworkCore;

/// <summary>同时释放独立交易作用域，核对账务、交易消息及两个消费组的持久事实。</summary>
internal static class Concurrency
{
    internal static async Task Run(string output)
    {
        var probe = new DeliveryLog();
        var tracker = new Rollbacks();
        using var host = Payments.CreateBatch(tracker);
        using var consumers = ConsumerHost.Create(probe.Register);
        await Payments.Initialize(host, batch: true);
        await host.StartAsync();
        await ConsumerHost.InitializeAsync(consumers);
        await Meter.Initialize();
        var pay = new Payments(host);
        int processing = 0, conflicts = 0;
        var facts = new List<object>();
        async Task<Receipt?[]> Race(IEnumerable<(long Tenant, PostPayment Post)> requests)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = requests.Select(async pair =>
            {
                await gate.Task;
                try { return await pay.Post(pair.Tenant, pair.Post, timeout.Token); }
                catch (IdempotencyException error) when (error.Status == ClaimStatus.Conflict)
                {
                    Interlocked.Increment(ref conflicts);
                    return null;
                }
                catch (IdempotencyException error) when (error.Status == ClaimStatus.Processing)
                {
                    Interlocked.Increment(ref processing);
                    return await pay.InScope(pair.Tenant, "cashier", async sp =>
                    {
                        var key = new PaymentPolicy().Describe(pair.Post).Key(sp.GetRequiredService<IOperationScope>().Key);
                        var store = sp.GetProvider<IIdempotencyStore>();
                        for (var n = 0; n < 120; n++)
                        {
                            var record = await store.InspectAsync(key, timeout.Token);
                            if (record is { Completed: true })
                                return await sp.GetRequiredService<ICompletedResult<PostPayment, Receipt>>()
                                    .ReadAsync(pair.Post, timeout.Token);
                            await Task.Delay(50, timeout.Token);
                        }
                        throw new TimeoutException("只能核实，禁止重做");
                    });
                }
            }).ToArray();
            Check(tasks.Length == 8, "并发宽度");
            gate.SetResult();
            return await Task.WhenAll(tasks);
        }

        async Task Balance(long id, decimal expected, long tenant = 1) =>
            Check(await pay.InScope(tenant, "cashier", sp => sp.GetRequiredService<TradingContext>().Set<Account>()
                .Where(x => x.Id == id).Select(x => x.Balance).SingleAsync()) == expected, "当前余额 " + id);

        async Task<IntegrationEnvelope> Verify(long tenant, PostPayment post, decimal balance)
        {
            var number = post.PaymentNo;
            var row = await pay.InScope(tenant, "cashier", sp => sp.GetRequiredService<TradingContext>().Set<Ledger>()
                .SingleAsync(x => x.Scope == $"tenant/{tenant}" && x.PaymentNo == number));
            Check(row.Balance == balance && row.AccountId == post.AccountId && row.Amount == post.Amount &&
                row.Channel == post.Channel && row.Merchant == post.Merchant && !row.Debit, "唯一业务流水 " + number);
            var message = await pay.Notice(number, tenant);
            Check(message.Data.Deserialize<PaymentNotice>() ==
                new PaymentNotice(number, post.AccountId, post.Amount, false), "逻辑通知 " + number);
            foreach (var group in new[] { "device", "report" })
                Check((await probe.Wait(tenant, number, group)).MessageId == message.MessageId, "分组投递号");
            await Meter.Receive(message);
            await AssertReport(message);
            facts.Add(new { tenant, number, post.AccountId, post.Amount, balance, message.MessageId,
                ledger = 1, instruction = 1, receipt = 1, report = 1,
                deviceCalls = probe.Count(tenant, number, "device"), reportCalls = probe.Count(tenant, number, "report") });
            return message;
        }

        var same = new PostPayment(101, "P", "M", "same", 100);
        var callbacks = await Race(Enumerable.Repeat((1L, same), 8));
        Check(callbacks.All(x => x == new Receipt("same", 300)), "同参回执");
        await Balance(101, 300);
        var original = await Verify(1, same, 300);
        var one = same with { AccountId = 102, PaymentNo = "compete" };
        var two = one with { AccountId = 103, Amount = 99 };
        var contenders = Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? one : two).ToArray();
        var results = await Race(contenders.Select(x => (1L, x)));
        var winner = contenders.Where((_, i) => results[i] != null).Distinct().Single();
        Check(conflicts == 4 && results.Select((x, i) => x == (contenders[i] == winner ?
            new Receipt("compete", 200 + winner.Amount) : null)).All(x => x), "失败方不得取得另一账户回执");
        await Verify(1, winner, 200 + winner.Amount);
        foreach (var account in new long[] { 102, 103 }) await Balance(account, account == winner.AccountId ? 200 + winner.Amount : 200);

        var hot = Enumerable.Range(0, 8).Select(i => same with { AccountId = 104, Amount = 1, PaymentNo = $"hot-{i}" }).ToArray();
        var receipts = await Race(hot.Select(x => (1L, x)));
        Check(receipts.Select(x => x!.Balance).Order().SequenceEqual(Enumerable.Range(201, 8).Select(x => (decimal)x)), "逐笔余额");
        for (int i = 0; i < hot.Length; i++) await Verify(1, hot[i], receipts[i]!.Balance);
        await Balance(104, 208);

        var a = same with { AccountId = 105, PaymentNo = "parallel" };
        var b = a with { AccountId = 201, Amount = 50 };
        var cross = await Race(Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? (1L, a) : (2L, b)));
        await probe.Paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        foreach (var (tenant, item) in new[] { (1L, a), (2L, b) })
        {
            var report = await probe.Wait(tenant, item.PaymentNo, "report");
            await AssertReport(report);
            Check(await Meter.Facts(report) == (0L, 0L), "设备暂停期间无指令");
            await Balance(item.AccountId, 200 + item.Amount, tenant);
        }
        probe.Resume.SetResult();
        Check(cross.Select((x, i) => x?.Balance == (i % 2 == 0 ? 300 : 250)).All(x => x), "租户隔离");
        await Verify(1, a, 300);
        await Verify(2, b, 250);

        var later = same with { PaymentNo = "later", Amount = 7 };
        Check((await pay.Send(1, later)).Balance == 307, "后续交易");
        await Verify(1, later, 307);
        await Expire(host, consumers, same, original);
        Check((await pay.Send(1, same)).Balance == 300 && (await pay.Notice("same", 1)).MessageId == original.MessageId,
            "清理后原始余额和消息不变");
        var fresh = original with { MessageId = Guid.NewGuid() };
        foreach (var copy in new[] { original, fresh, original, fresh })
        {
            await probe.Replay(pay, copy);
            await Meter.Receive(copy);
            await AssertReport(copy);
        }
        await Balance(101, 307);
        Check(await pay.InScope(1, "cashier", sp => sp.GetRequiredService<TradingContext>().Set<Ledger>()
            .Where(x => x.PaymentNo == "same").Select(x => x.Balance).SingleAsync()) == 300, "重投后流水");
        await consumers.StopAsync();
        await host.StopAsync();
        Check(probe.Errors == 0 && probe.Unknown == 0 && conflicts == 4, "意外失败或未决");
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            seed = "fixed-101-201", width = 8, timeoutSeconds = 60, maxRetries = 64, conflicts, processing,
            rollbackRetries = tracker.Count, deliveryRetries = probe.Retries, errors = probe.Errors, unknown = probe.Unknown,
            reportsBeforeDevice = 2, facts, replay = new { cleared = 4, current = 307, historical = 300,
                fresh.MessageId, deviceCalls = probe.Count(1, "same", "device"), reportCalls = probe.Count(1, "same", "report") }
        }));
    }

    internal static async Task AssertReport(IntegrationEnvelope message)
    {
        var item = new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!);
        Check(await Meter.Execute("""
            SELECT count(*) FROM "Report" WHERE "TenantId"=@t AND "BusinessKey"=@key AND "Fingerprint"=@fp AND "Amount"=@amount
            """, ("t", message.TenantId!.Value), ("key", item.BusinessKey), ("fp", item.Fingerprint),
            ("amount", item.Payment.Amount)) == 1, "独立报表事实");
    }

    private static async Task Expire(IHost writer, IHost consumer, PostPayment post, IntegrationEnvelope message)
    {
        foreach (var host in new[] { writer, consumer })
        {
            await using var scope = host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, host == writer ? "cashier" : "delivery"));
            using var tenant = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(1));
            var partition = sp.GetRequiredService<IOperationScope>().Key;
            DbContext db = host == writer ? sp.GetRequiredService<TradingContext>() : sp.GetRequiredService<ConsumerDb>();
            string[] keys = host == writer ? [new PaymentPolicy().Describe(post).Key(partition)] :
                [ConsumptionKey.Create("device", partition, message), ConsumptionKey.Create("report", partition, message),
                 new InstructionPolicy().Describe(new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!)).Key(partition)];
            var records = db.Set<ExecutionRecord>().Where(r => keys.Contains(r.Key));
            Check(await records.Where(r => r.Completed).ExecuteUpdateAsync(set =>
                set.SetProperty(r => r.Until, DateTimeOffset.UtcNow.AddDays(-1))) == keys.Length, "设置已完成记录到期");
            Check(await sp.GetRequiredService<IDatabaseIdempotencyCleanup>().DeleteExpiredAsync() == keys.Length &&
                !await records.AnyAsync(), "删除技术记录");
        }
    }

    /// <summary>本轮只统计发生在交易端且已落到数据库的真实回滚。</summary>
    private sealed class Rollbacks : DbTransactionInterceptor
    {
        internal int Count;
        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref Count);
            return Task.CompletedTask;
        }
    }
}
