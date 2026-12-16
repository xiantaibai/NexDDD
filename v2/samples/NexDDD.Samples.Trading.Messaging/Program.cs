using NexDDD.Context;
using NexDDD.Integration;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexDDD.Dispatching;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Samples.Trading.Messaging;

#if !PUBLISHER_ONLY
if (args.Contains("--groups"))
{
    using var consumers = ConsumerHost.Create();
    await ConsumerHost.InitializeAsync(consumers);
    await using var execution = consumers.Services.CreateAsyncScope();
    var sp = execution.ServiceProvider;
    var publisher = sp.GetRequiredService<IIntegrationTransport>();
    var data = JsonSerializer.SerializeToElement(new PaymentNotice("demo", 1, 100, false));
    var envelope = new IntegrationEnvelope(Guid.NewGuid(), PaymentRoutes.Name, PaymentRoutes.Version, DateTimeOffset.UtcNow,
        data, 1, "trading", "demo", null);
    await publisher.PublishAsync(envelope, default);
    using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    await sp.GetRequiredService<ITenantScope>().RunAsync(TenantScope.For(1), async (inner, ct) =>
    {
        var reader = inner.GetRequiredService<ConsumerDb>();
        while (!await reader.Set<Instruction>().AnyAsync(ct) || !await reader.Set<Report>().AnyAsync(ct))
            await Task.Delay(100, ct);
        Console.WriteLine("设备组已登记待执行指令，报表组已登记到账金额。");
    }, timeout.Token);
    await consumers.StopAsync();
    return;
}

#endif

var interrupt = args.Contains("--interrupt-after-commit");
using var host = MessagingHost.Create(interrupt: interrupt);
await using var scope = host.Services.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
if (await db.Database.EnsureCreatedAsync())
{
    db.Add(new Account(1, 200));
    await db.SaveChangesAsync();
}
await host.StartAsync();
await MessagingHost.WaitForQueuesAsync(PaymentRoutes.Verification + ".v1");
var key = interrupt ? "interrupt" : "sample";
var result = await scope.ServiceProvider.GetRequiredService<ICommandDispatcher>()
    .SendAsync(new PostPayment(1, "P", "M", key, 100));
var delivery = await host.Services.GetRequiredService<Deliveries>().NextAsync(key);
Console.WriteLine($"余额 {result.Balance}，已收到 {delivery.Topic}，消息号 {delivery.MessageId}。");
await host.StopAsync();
