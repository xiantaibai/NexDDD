using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DotNetCore.CAP;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Integration;
using NexDDD.Observability;
using NexDDD.Provider.Cap;
using NexDDD.Provider.Cap.PostgreSql;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;
using Npgsql;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("请通过 eng/with-messaging.sh 运行隔离基准。");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Database = "nexddd_test", Username = "postgres",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
}.ConnectionString;
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
var services = builder.Services;
var sql = 0L;
void Configure(DbContextOptionsBuilder options)
{
    options.UseNpgsql(connection);
    options.LogTo(_ => Interlocked.Increment(ref sql), [RelationalEventId.CommandExecuted]);
}
var raw = new DbContextOptionsBuilder<Database>();
Configure(raw);
services.AddKeyedScoped("raw", (_, _) => new Database(raw.Options));
services.AddCap(options =>
{
    options.UsePostgreSql(connection);
    options.UseRabbitMQ(broker =>
    {
        broker.HostName = "127.0.0.1";
        broker.Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_AMQP_PORT")!);
        broker.UserName = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_USER")!;
        broker.Password = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_PASS")!;
        broker.PublishConfirms = true;
    });
});
var nex = services.AddNexDDD().AddEntityFrameworkCore<Database>(Configure)
    .AddIntegrationEvents("bench").AddCapTransport().AddCapPostgresTransaction();
var telemetry = args.Contains("--telemetry");
if (telemetry) nex.AddNexDddTelemetry();
using var host = builder.Build();
host.Services.ValidateNexDDD();
await using (var seed = host.Services.CreateAsyncScope())
{
    var db = seed.ServiceProvider.GetRequiredKeyedService<Database>("raw");
    await db.Database.EnsureCreatedAsync();
    db.AddRange(Enumerable.Range(1, 1000).Select(id => new Balance(id)));
    await db.SaveChangesAsync();
}
await host.StartAsync();

const int rounds = 100;
const int warmup = 15;
var txTicks = 0L;
Console.WriteLine($"对照环境 .NET {Environment.Version}，逻辑处理器 {Environment.ProcessorCount}，OpenTelemetry {telemetry}。");
Console.WriteLine("| 场景 | 路径 | P50 ms | P95 ms | P99 ms | 次/秒 | 异常数 | 预期冲突 | 分配 B/次 | EF 命令/次 | 事务 ms/次 |");
Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
foreach (var scenario in new[] { "主键", "Page", "Slice", "入账", "热点", "登记" })
{
    foreach (var mode in new[] { false, true })
        for (var i = 0; i < warmup; i++) await Run(scenario, mode);
    var values = new Stats[] { new(), new() };
    for (var i = 0; i < rounds; i++)
    {
        foreach (var mode in new[] { i % 2 == 0, i % 2 != 0 })
        {
            var result = values[mode ? 1 : 0];
            var start = Stopwatch.GetTimestamp();
            var bytes = GC.GetTotalAllocatedBytes(false);
            var commands = sql;
            var tx = txTicks;
            result.Conflicts += await Run(scenario, mode);
            result.Times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            result.Bytes += GC.GetTotalAllocatedBytes(false) - bytes;
            result.Sql += sql - commands;
            result.Transaction += txTicks - tx;
        }
    }
    for (var i = 0; i < 2; i++)
    {
        var r = values[i];
        r.Times.Sort();
        if (r.Conflicts != (scenario == "热点" ? rounds : 0)) throw new InvalidOperationException("冲突计数异常。");
        Console.WriteLine($"| {scenario} | {(i == 0 ? "EF" : "NexDDD")} | {r.Times[49]:F3} | {r.Times[94]:F3} | {r.Times[98]:F3} | {1000 / r.Times.Average():F1} | 0 | {r.Conflicts} | {r.Bytes / rounds} | {r.Sql / (double)rounds:F2} | {r.Transaction * 1000.0 / Stopwatch.Frequency / rounds:F3} |");
    }
}
await using (var verify = host.Services.CreateAsyncScope())
{
    var db = verify.ServiceProvider.GetRequiredKeyedService<Database>("raw");
    var count = 2 * (warmup + rounds);
    if (await db.Set<Movement>().CountAsync() != 2 * count ||
        await db.Set<Balance>().SumAsync(x => x.Amount) != 2 * count ||
        await db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM cap.published").SingleAsync() != count)
        throw new InvalidOperationException("账务或待发登记计数不符。");
    Console.WriteLine($"核对通过。流水 {2 * count} 份，消息 {count} 条。");
}
await host.StopAsync();

async Task<int> Run(string scenario, bool framework)
{
    if (scenario == "热点")
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        async Task<int> Write()
        {
            try
            {
                await Perform(scenario, framework, async () =>
                {
                    if (Interlocked.Increment(ref arrived) == 2) gate.TrySetResult();
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(15));
                });
                return 0;
            }
            catch (Exception ex) when (ex is ConcurrencyConflictException or DbUpdateConcurrencyException)
            {
                return 1;
            }
        }
        return (await Task.WhenAll(Write(), Write())).Sum();
    }
    await Perform(scenario, framework, null);
    return 0;
}

async Task Perform(string scenario, bool framework, Func<Task>? barrier)
{
    await using var scope = host.Services.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var db = framework ? sp.GetRequiredService<Database>() : sp.GetRequiredKeyedService<Database>("raw");
    if (scenario == "主键")
    {
        var row = framework ? await sp.GetRequiredService<IReadRepository<Balance, long>>().GetAsync(500)
            : await db.Set<Balance>().AsNoTracking().SingleAsync(x => x.Id == 500);
        if (row.Id != 500) throw new InvalidOperationException();
        return;
    }
    if (scenario is "Page" or "Slice")
    {
        var query = (framework ? sp.GetRequiredService<ILinqQuery<Balance>>().Query() : db.Set<Balance>().AsNoTracking())
            .OrderBy(x => x.Id).Select(x => x.Id);
        long total = 1000;
        IReadOnlyList<long> items;
        if (framework && scenario == "Page")
        {
            var page = await query.ToPageAsync(10, 25);
            items = page.Items;
            total = page.Total;
        }
        else if (framework) items = (await query.ToSliceAsync(10, 25)).Items;
        else
        {
            if (scenario == "Page") total = await query.LongCountAsync();
            var rows = await query.Skip(225).Take(scenario == "Page" ? 25 : 26).ToListAsync();
            if (rows.Count == 26) rows.RemoveAt(25);
            items = rows;
        }
        if (total != 1000 || items.Count != 25 || items[0] != 226) throw new InvalidOperationException();
        return;
    }

    var start = Stopwatch.GetTimestamp();
    try
    {
        if (scenario == "登记")
        {
            var instant = DateTimeOffset.UtcNow;
            var id = Guid.CreateVersion7();
            var data = new Registered(10);
            if (framework)
            {
                await using var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync();
                await sp.GetRequiredService<IIntegrationPublisher>().PublishAsync(data, instant, id, "bench");
                await unit.CompleteAsync();
            }
            else
            {
                var cap = sp.GetRequiredService<ICapPublisher>();
                await using var tx = await db.Database.BeginTransactionAsync(cap, false);
                var envelope = new IntegrationEnvelope(id, "bench.registered", 1, instant,
                    JsonSerializer.SerializeToElement(data), null, "bench", "bench", null);
                await cap.PublishAsync(envelope.Topic, envelope);
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            return;
        }

        await using var owned = framework ? await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync() : null;
        await using var transaction = framework ? null : await db.Database.BeginTransactionAsync();
        var accountId = scenario == "热点" ? 2L : 1L;
        var account = framework ? await sp.GetRequiredService<IRepository<Balance, long>>().GetAsync(accountId)
            : await db.Set<Balance>().SingleAsync(x => x.Id == accountId);
        if (barrier != null) await barrier();
        account.Amount += 1;
        var movement = new Movement(Guid.CreateVersion7(), accountId, 1);
        if (framework)
        {
            await sp.GetRequiredService<IRepository<Movement, Guid>>().AddAsync(movement);
            await owned!.CompleteAsync();
        }
        else
        {
            account.Version++;
            db.Add(movement);
            await db.SaveChangesAsync();
            await transaction!.CommitAsync();
        }
    }
    finally
    {
        Interlocked.Add(ref txTicks, Stopwatch.GetTimestamp() - start);
    }
}

/// <summary>累计单个路径的单次耗时、进程分配量和数据库命令数。</summary>
internal sealed class Stats
{
    public List<double> Times { get; } = [];
    public long Bytes, Sql, Transaction;
    public int Conflicts;
}

/// <summary>在相同库表、主键与版本条件下对照直接 EF 和框架路径。</summary>
internal sealed class Database(DbContextOptions<Database> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Balance>();
        model.Entity<Movement>();
        model.ConfigureNexDDD();
    }
}

/// <summary>承载并发版本与简化余额的基准模型。</summary>
internal sealed class Balance(long id) : AggregateRoot(id), IHasVersion
{
    public int Amount { get; set; }
    public long Version { get; set; } = 1;
}

/// <summary>每次成功入账都必须写入同一事务的独立流水。</summary>
internal sealed record Movement(Guid Id, long AccountId, int Amount) : IAggregateRoot<Guid>;

/// <summary>固定相同业务载荷，比较直接 CAP 与框架登记路径。</summary>
[EventContract("bench.registered", 1)]
internal sealed record Registered(int Amount) : IIntegrationEvent;
