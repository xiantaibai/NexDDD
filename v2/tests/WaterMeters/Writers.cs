using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NexDDD.UnitOfWork;

/// <summary>只在指定子进程里的真实业务提交完成后退出或丢弃确认，避免把回滚当作已提交。</summary>
sealed class LostReply(string mode) : DbTransactionInterceptor
{
    internal bool Injected;
    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken ct = default)
    {
        if (data.Context!.ChangeTracker.Entries<Posting>().Any())
        {
            if (mode == "lost") Environment.Exit(81);
            if (mode == "unknown")
            {
                Injected = true;
                throw new IOException("丢弃已提交的响应");
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>隔离应用的多进程写入试验，进程之间仅交换就绪标记和回执，账务一致性由数据库保障。</summary>
static class Writers
{
    internal static async Task Child(string mode, string dir)
    {
        var interceptor = new LostReply(mode);
        var worker = mode switch
        {
            "lost" => 2, "restart" => 3, "unknown" => 4, "left" => 5, "right" => 6,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        using var host = Create(interceptor, subscribe: false, capWorker: worker);
        await host.StartAsync();
        var client = new Client(host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var gate = new AccountGate(31);
        var ct = deadline.Token;
        if (mode is "left" or "right")
        {
            await File.WriteAllTextAsync(Path.Combine(dir, mode + ".ready"), "1", ct);
            while (!File.Exists(Path.Combine(dir, "start"))) await Task.Delay(10, ct);
        }
        var list = new List<Payment>();
        var count = mode is "left" or "right" ? 8 : 1;
        for (int i = 0; i < count; i++)
        {
            var request = mode switch
            {
                "lost" or "restart" => new Charge(701, "lost", 100),
                "unknown" => new Charge(701, "unknown", 10),
                _ => new Charge(701, $"{mode}-{i}", 1)
            };
            using var permit = await gate.Enter((11, request.Account), TimeSpan.FromSeconds(20), ct);
            var attempt = new Attempt();
            var result = await client.Pay(11, request, ct, attempt: attempt);
            if (mode == "restart") Check(result == 300 && attempt.Calls == 0, "重启只读历史");
            if (mode == "unknown")
                Check(result == 310 && interceptor.Injected && attempt.Calls == 1 &&
                    attempt.Outcome == TransactionOutcome.Unknown, "提交结果未知仅查证");
            list.Add(new Payment(11, request, result));
        }
        await File.WriteAllTextAsync(Path.Combine(dir, mode), JsonSerializer.Serialize(list), ct);
        await host.StopAsync();
    }

    internal static async Task<object> CheckProcesses(Client client)
    {
        await Book.Seed(client, 11, 701);
        var opening = await Book.Balances();
        var dir = Directory.CreateTempSubdirectory("water-");
        string FileName(string name) => Path.Combine(dir.FullName, name);
        try
        {
            await Processes.Launch(81, "writer", "lost", dir.FullName);
            await Processes.Launch(0, "writer", "restart", dir.FullName);
            await Processes.Launch(0, "writer", "unknown", dir.FullName);
            var left = Processes.Launch(0, "writer", "left", dir.FullName);
            var right = Processes.Launch(0, "writer", "right", dir.FullName);
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (!File.Exists(FileName("left.ready")) || !File.Exists(FileName("right.ready")))
            {
                if (left.IsFaulted) await left;
                if (right.IsFaulted) await right;
                await Task.Delay(30, ready.Token);
            }
            await File.WriteAllTextAsync(FileName("start"), "1");
            await Task.WhenAll(left, right);
            var expected = new[] { "restart", "unknown", "left", "right" }
                .SelectMany(name => JsonSerializer.Deserialize<List<Payment>>(File.ReadAllText(FileName(name)))!).ToList();
            foreach (var item in expected)
            {
                await Delivery.Wait(11, item.Request.Payment, "device");
                await Delivery.Wait(11, item.Request.Payment, "report");
                await Book.Ack(11, item.Request);
            }
            var facts = await Book.Reconcile(opening, expected);
            var balance = (await Book.Balances())[(11, 701)];
            Check(balance == 326 && facts.Count == 18, "双进程最终余额及交易数");
            return new { lostExit = 81, replay = 300, unknownCalls = 1, writers = 2, balance, facts };
        }
        finally { dir.Delete(true); }
    }
}
