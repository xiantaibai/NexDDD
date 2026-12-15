using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Samples.Trading.Messaging;

var legacy = Path.GetFullPath(args.Single());
if (!File.Exists(legacy)) throw new InvalidOperationException("请先编译 1.x 回调入口。");
using var consumers = ConsumerHost.Create();
await ConsumerHost.InitializeAsync(consumers);
using var writer = MessagingHost.Create(nex => nex
    .AddMultiTenancy<ScopeGrant>((_, _) => MessagingHost.Connection)
    .AddCommandBehavior(typeof(WriterCheck)), exchange: "nexddd.consumers");
await using var entry = writer.Services.CreateAsyncScope();
var sp = entry.ServiceProvider;
using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "migration"));
using var tenant = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(1));
var db = sp.GetRequiredService<TradingContext>();
await db.Database.EnsureCreatedAsync();
db.Add(new Account(1, 200));
await db.SaveChangesAsync();
db.ChangeTracker.Clear();
await db.Database.ExecuteSqlRawAsync("""
    CREATE TABLE cutover (tenant bigint PRIMARY KEY, writer text NOT NULL, watermark bigint NOT NULL);
    INSERT INTO cutover VALUES (1, 'legacy', 0)
    """);
await writer.StartAsync();
await MessagingHost.WaitForQueuesAsync("verification.v1");
await CheckLegacy("100", "待核实");
await Switch("legacy", "paused", 0);
await CheckLegacy("100", "已暂停");
await Switch("paused", "v2", 0);
await CheckLegacy("100", "已暂停");
var command = new PostPayment(1, "P", "M", "cutover", 100);
var commands = sp.GetRequiredService<ICommandDispatcher>();
var receipt = await commands.SendAsync(command);
if (receipt.Balance != 300 || receipt != await commands.SendAsync(command))
    throw new InvalidOperationException("2.0 回执不一致。");
var delivered = await writer.Services.GetRequiredService<Deliveries>().NextAsync("cutover");
if (delivered.TenantId != 1) throw new InvalidOperationException("消息租户不匹配。");
await Switch("v2", "paused", 1);
await Reconcile();
await Switch("paused", "legacy", 1);
await CheckLegacy("100", "原回执 300.00");
await CheckLegacy("100", "原回执 300.00");
await CheckLegacy("101", "参数冲突");
try
{
    await commands.SendAsync(command with { PaymentNo = "write-after-rollback" });
    throw new InvalidOperationException("切换后仍可通过新入口写入。");
}
catch (UnauthorizedAccessException)
{
    Console.WriteLine("已拒绝失去写入权的 2.0 请求。");
}
await Reconcile();
await writer.StopAsync();
await consumers.StopAsync();
Console.WriteLine("切流回退复验通过。余额 200 至 300，流水、完成标记、关键审计、待发、设备指令及报表各一条。");

async Task CheckLegacy(string amount, string expected)
{
    var settings = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
    settings.ArgumentList.Add(legacy);
    settings.ArgumentList.Add(amount);
    using var child = Process.Start(settings)!;
    var text = await child.StandardOutput.ReadToEndAsync();
    await child.WaitForExitAsync();
    if (child.ExitCode != 0 || text.Trim() != expected)
        throw new InvalidOperationException("旧入口未按预期核对流水或拒绝请求。");
    Console.WriteLine($"1.x 回调核对通过，{expected}。");
}

async Task Switch(string previous, string next, long watermark)
{
    var affected = await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE cutover SET writer={next},watermark={watermark} WHERE tenant=1 AND writer={previous}");
    if (affected != 1) throw new InvalidOperationException("切流写入权不匹配。");
}

async Task Reconcile()
{
    db.ChangeTracker.Clear();
    var account = await db.Set<Account>().AsNoTracking().SingleAsync();
    var state = await db.Set<ExecutionRecord>().SingleAsync();
    var ledger = await db.Set<Ledger>().SingleAsync();
    var proof = await db.Set<AuditEntry>().SingleAsync();
    var key = new PaymentPolicy().Describe(command).Key("tenant/1");
    if (account.Balance != 300 || account.Version != 2 || ledger.Amount != 100 || ledger.Balance != 300 ||
        state.Key != key || !state.Completed || proof.ResourceId != ledger.Id.ToString() ||
        await db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM cap.published").SingleAsync() != 1)
        throw new InvalidOperationException("交易对账失败。");
    await using var local = consumers.Services.CreateAsyncScope();
    var services = local.ServiceProvider;
    using var identity = services.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    await services.GetRequiredService<ITenantScope>().RunAsync(TenantScope.For(1), async (inner, ct) =>
    {
        var reader = inner.GetRequiredService<ConsumerDb>();
        while (!await reader.Set<Instruction>().AnyAsync(ct) || !await reader.Set<Report>().AnyAsync(ct))
            await Task.Delay(100, ct);
        var order = await reader.Set<Instruction>().SingleAsync(ct);
        var report = await reader.Set<Report>().SingleAsync(ct);
        if (order.BusinessKey != report.BusinessKey || report.Amount != 100) throw new InvalidOperationException("下游对账失败。");
    }, stop.Token);
}

/// <summary>只允许隔离迁移进程进入本次演练的业务范围。</summary>
internal sealed class ScopeGrant : ITenantAccess
{
    public bool CanEnter(Actor actor, TenantScope target) =>
        actor == new Actor(ActorKind.Service, "migration") && target.Id == 1;
}

/// <summary>在业务事务中锁定写入权行，切流必须等待已获准的事务结束。</summary>
internal sealed class WriterCheck(TradingContext db) : ICommandBehavior<PostPayment, Receipt>
{
    public async Task<Receipt> InvokeAsync(PostPayment request, Func<CancellationToken, Task<Receipt>> next, CancellationToken ct)
    {
        var result = await db.Database.SqlQueryRaw<string>("SELECT writer AS \"Value\" FROM cutover WHERE tenant=1 FOR UPDATE")
            .ToListAsync(ct);
        return result.Single() == "v2" ? await next(ct) : throw new UnauthorizedAccessException();
    }
}
