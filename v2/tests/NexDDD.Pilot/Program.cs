global using System.Diagnostics;
global using System.Text.Json;
global using Microsoft.EntityFrameworkCore;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Hosting;
global using NexDDD.Context;
global using NexDDD.DependencyInjection;
global using NexDDD.Dispatching;
global using NexDDD.Idempotency;
global using NexDDD.Integration;
global using NexDDD.Samples.Trading.Application;
global using NexDDD.Samples.Trading.Domain;
global using NexDDD.Samples.Trading.Infrastructure;
global using NexDDD.Samples.Trading.Messaging;
global using Npgsql;
global using static Pilot;

if (Environment.GetEnvironmentVariable("NEXDDD_PILOT") != "1")
    throw new InvalidOperationException("请使用 eng/run-pilot.sh 分配隔离环境。");
if (args is ["child", var point, var marker])
{
    await Faults.Child(point, marker);
    return;
}
if (args is ["writer"])
{
    await Writer.Run();
    return;
}
if (args is ["cluster" or "cluster-smoke" or "rolling", var clusterPath])
{
    await Cluster.Run(clusterPath, args[0] == "cluster-smoke", args[0] == "rolling");
    return;
}
if (args is ["broker", var brokerPath, var signal])
{
    await BrokerDrill.Run(brokerPath, signal);
    return;
}
if (args is ["capacity", var capacityPath])
{
    await Capacity.Run(capacityPath);
    return;
}
if (args is ["soak", var minutes, var soakPath])
{
    await Soak.Run(int.Parse(minutes), soakPath);
    return;
}
if (args is ["concurrency", var path])
{
    await Concurrency.Run(path);
    return;
}
if (args is ["recovery", var report])
{
    await Review.Run(report);
    return;
}
if (args is ["review-child", var reviewId, var phase])
{
    await Review.Restart(Guid.Parse(reviewId), phase);
    return;
}
if (args is ["metrics" or "metrics-smoke" or "spread" or "spread-serial", var target])
{
    await Profiles.Run(target, args[0]);
    return;
}
await Pilot.Run(args.SingleOrDefault());

/// <summary>编排两租户合成交易、跨进程故障、人工核实、消息重投和模拟设备验收。</summary>
internal static class Pilot
{
    internal static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("试点未通过 " + step);
    }

    internal static async Task Run(string? output)
    {
        using var writer = Payments.Create();
        await Payments.Initialize(writer);
        await writer.StartAsync();
        await MessagingHost.WaitForQueuesAsync("verification.v1");
        var payments = new Payments(writer);
        var first = new PostPayment(1, "P", "M", "meter", 100);
        var other = first with { AccountId = 2 };
        var times = new Dictionary<string, double>();
        var audit = new List<object>();
        var message = await Faults.Interrupt("empty", async () =>
        {
            var receipt = await payments.Send(1, first);
            Check(receipt.Balance == 300 && receipt == await payments.Send(1, first), "历史回执");
            return await payments.Notice("meter", 1);
        });
        var timer = Stopwatch.StartNew();
        await Meter.Initialize();
        await Faults.Recover(message, VerifiedOutcome.NoEffect, audit);
        times["noEffectMs"] = timer.Elapsed.TotalMilliseconds;
        await Meter.Receive(message);
        var resend = message with { MessageId = Guid.NewGuid() };
        await Faults.Interrupt("applied", async () =>
        {
            await payments.Publish(resend);
            return resend;
        });
        timer.Restart();
        await Faults.Recover(resend, VerifiedOutcome.Applied, audit);
        times["appliedMs"] = timer.Elapsed.TotalMilliseconds;

        var second = await Faults.Interrupt("committed", async () =>
        {
            Check((await payments.Send(2, other)).Balance == 300, "跨租户入账");
            return await payments.Notice("meter", 2);
        });
        timer.Restart();
        var observer = new Observer();
        using var consumers = ConsumerHost.Create(services => observer.Register(services));
        await ConsumerHost.InitializeAsync(consumers);
        await payments.Publish(second);
        var replay = second with { MessageId = Guid.NewGuid() };
        await payments.Publish(replay);
        await observer.Wait(second, "device", ConsumptionResult.AlreadyProcessed);
        await observer.Wait(replay, "device", ConsumptionResult.Success);
        await observer.Wait(replay, "report");
        Check(!observer.Executed(second.MessageId), "已提交的消费被再次执行");
        times["commitMs"] = timer.Elapsed.TotalMilliseconds;
        await payments.Publish(message);
        await observer.Wait(message, "device", ConsumptionResult.AlreadyProcessed);
        await observer.Wait(message, "report");
        await Meter.Receive(second);
        await Meter.Receive(replay);
        var ledger = await payments.VerifyReplay(first);
        var debit = await payments.Notice("debit", 1);
        await observer.Wait(debit, "report");
        await observer.Wait(debit, "device");
        await payments.CheckScope(1, "full", 2, 40);
        await payments.CheckScope(1, "limited", 1, 100);
        await payments.CheckScope(2, "full", 1, 100);
        await payments.CheckScope(2, "limited", 1, 100);
        var device = await Meter.Verify();
        var performance = await Measurement.Run(payments, observer);
        await consumers.StopAsync();
        await writer.StopAsync();
        var evidence = JsonSerializer.Serialize(new
        {
            payments = ledger,
            notices = new[] { message.MessageId, second.MessageId, debit.MessageId },
            device, recovery = times, audit, performance
        }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(evidence);
        if (output != null) await File.WriteAllTextAsync(output, evidence + Environment.NewLine);
    }
}
