using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexDDD.Dispatching;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Samples.Trading.Messaging;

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
var key = interrupt ? "interrupt" : "sample";
var result = await scope.ServiceProvider.GetRequiredService<ICommandDispatcher>()
    .SendAsync(new PostPayment(1, "P", "M", key, 100));
var delivery = await host.Services.GetRequiredService<Deliveries>().NextAsync(key);
Console.WriteLine($"余额 {result.Balance}，已收到 {delivery.Topic}，消息号 {delivery.MessageId}。");
await host.StopAsync();
