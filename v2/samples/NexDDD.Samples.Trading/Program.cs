using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using Npgsql;

if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("请使用 eng/with-database.sh postgres 运行交易示例。");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
};
var services = new ServiceCollection();
services.AddTrading(o => o.UseNpgsql(connection.ConnectionString));
await using var host = services.BuildServiceProvider(true);
host.ValidateNexDDD();
await using var scope = host.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
await db.Database.EnsureCreatedAsync();
db.Add(new Account(1, 200));
await db.SaveChangesAsync();
var commands = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
var recharge = new PostPayment(1, "P", "M", "P1", 100);
var first = await commands.SendAsync(recharge);
var debit = await commands.SendAsync(new PostPayment(1, "P", "M", "D1", 80, true));
var replay = await commands.SendAsync(recharge);
if (first != replay || first.Balance != 300 || debit.Balance != 220 ||
    await db.Set<Ledger>().CountAsync() != 2 || (await db.Set<Account>().SingleAsync()).Balance != 220)
    throw new InvalidOperationException("交易流水、回执或余额不一致。");
Console.WriteLine("充值后余额 300，扣费后余额 220，重放充值仍返回原回执，共两笔流水。");

var statements = scope.ServiceProvider.GetRequiredService<PaymentReport>();
var now = DateTimeOffset.UtcNow;
var filter = new StatementFilter(now.AddDays(-1), now.AddDays(1), 1, "P");
var slice = await statements.Rows(filter, "amount").ToSliceAsync(1, 10);
var net = await statements.Filter(filter).SumAsync(x => x.Debit ? -x.Amount : x.Amount);
if (slice.HasMore || slice.Items.Count != 2 || net != 20)
    throw new InvalidOperationException("对账明细与净额不一致。");
Console.WriteLine($"对账单共 {slice.Items.Count} 笔，净入账 {net}。");
