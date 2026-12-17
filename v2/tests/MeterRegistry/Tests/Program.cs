using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var clock = Stopwatch.StartNew();
if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres") throw new InvalidOperationException("需要隔离库");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Username = "postgres", Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD"), Database = "nexddd_test"
};
var trace = new TraceSql();
await using var services = Setup.Build(connection.ConnectionString, trace);
var owner = new User("owner", 11, null);
var other = new User("other", 22, null);
var a = new User("clerk", 11, "A");
var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
var filter = new Filter(start, start.AddDays(2));
var cases = new List<string>();
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    cases.Add(name);
}
async Task Reject<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T) { cases.Add(name); return; }
    throw new InvalidOperationException(name);
}
Task<T> Call<T>(User user, Func<Registry, Task<T>> action) =>
    Setup.Run(services, user, user.Tenant, sp => action(sp.GetRequiredService<Registry>()));
Task<T> Read<T>(User user, Func<Lookup, Task<T>> action) =>
    Setup.Run(services, user, user.Tenant, sp => action(sp.GetRequiredService<Lookup>()));
Task<Guid> Add(User user, string number, string merchant, int day = 0) =>
    Call(user, app => app.Create(number, merchant, "表" + number, start.AddDays(day)));
Task<Detail?> Find(User user, Guid id) => Read(user, q => q.Find(id));
Task<bool> Rename(User user, Guid id, string name, long version = 1) =>
    Call(user, app => app.Change(id, version, name));

Check(await Setup.Run(services, owner, 11, sp => sp.GetRequiredService<MeterDb>().Database.EnsureCreatedAsync()), "fresh");
var schemaMs = clock.Elapsed.TotalMilliseconds;
var first = await Add(owner, "001", "A");
Check(await Find(a, first) is { Number: "001", Name: "表001", Version: 1, Active: true }, "create-detail");
var firstMs = clock.Elapsed.TotalMilliseconds;
Console.WriteLine("首笔建档与查询通过");
await Reject<Duplicate>(() => Add(owner, "001", "B"), "duplicate-number");
await Reject<ArgumentException>(() => Rename(a, first, " "), "blank-name");
await Reject<UnauthorizedAccessException>(() => Add(a, "999", "B"), "forbidden-merchant");
await Reject<UnauthorizedAccessException>(() => Setup.Run(services, owner, 22, _ => Task.FromResult(0)), "wrong-tenant");
var second = await Add(owner, "002", "B");
await Add(owner, "003", "A");
await Add(owner, "004", "A", 1);
await Add(owner, "005", "B", 2);
var foreign = await Add(other, "001", "B");
await Add(other, "002", "A");
Check(await Find(other, foreign) is { Merchant: "B" } && await Find(owner, foreign) == null, "tenant-reuse");
Check(await Find(a, second) == null, "merchant-detail");
await Reject<Missing>(() => Rename(a, second, "拒绝"), "forbidden-change");
await Reject<Missing>(() => Rename(other, first, "拒绝"), "foreign-change");
a.CanWrite = false;
await Reject<UnauthorizedAccessException>(() => Rename(a, first, "拒绝"), "revoked");
a.CanWrite = true;
trace.Start();
Check(await Call(owner, app => app.Change(second, 1, null)), "deactivate");
var writeSql = trace.Stop();
var condition = writeSql.Single(cmd => cmd.Contains("UPDATE")).Split("WHERE").Last();
Check(new[] { "Id", "TenantId", "Merchant", "Version" }.All(key => condition.Contains($"\"{key}\"")), "conditional-update");
Check(await Find(owner, second) is { Active: false, Version: 2 }, "inactive-detail");
await Reject<InvalidOperationException>(() => Rename(owner, second, "停用后改名", 2), "inactive-rule");

// 强制两个作用域完成同版本查询后才允许继续，排除两个请求先后执行的假阳性。
var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int entered = 0;
trace.AfterRead = async () =>
{
    if (Interlocked.Increment(ref entered) == 2) ready.TrySetResult();
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
};
async Task<bool> Race(string name)
{
    try { return await Rename(a, first, name); }
    catch (Conflict) { return false; }
}
var pair = await Task.WhenAll(Race("东区"), Race("西区"));
trace.AfterRead = null;
Check(entered == 2 && pair.Count(x => x) == 1, "one-writer");
Check(await Find(owner, first) is { Version: 2 } hit && hit.Name == (pair[0] ? "东区" : "西区"), "winner");
await Reject<Conflict>(() => Rename(a, first, "旧版本"), "stale");
Console.WriteLine("同版本双写仅一次成功，另一笔版本冲突");

var sql = new Dictionary<string, string[]>();
async Task<T> Measure<T>(string name, int count, Func<Lookup, Task<T>> query)
{
    trace.Start();
    var result = await Read(owner, query);
    sql[name] = trace.Stop();
    Check(sql[name].Length == count, name + "-sql");
    return result;
}
string Numbers(IEnumerable<Row> items) => string.Join(",", items.Select(x => x.Number));
var page = await Measure("page", 2, q => q.Page(filter, "time", 1, 2));
Check(page.Total == 4 && Numbers(page.Items) == "001,002", "page");
var slice = await Measure("slice", 1, q => q.Slice(filter, "time", 2, 2));
Check(!slice.HasMore && Numbers(slice.Items) == "003,004", "slice");
async Task<string> Export(Lookup q, Filter f)
{
    var rows = new List<Row>();
    await foreach (var row in q.Export(f, "time")) rows.Add(row);
    return Numbers(rows);
}
Check(await Measure("export", 1, q => Export(q, filter)) == "001,002,003,004", "export");
var summary = await Measure("summary", 1, q => q.Summary(filter));
Check(summary.Count == 2 && summary[true] == 3 && summary[false] == 1, "group");
Check(await Read(a, q => Export(q, filter)) == "001,003,004", "merchant-export");
Check((await Read(a, q => q.Summary(filter))).Values.Sum() == 3, "merchant-group");
Check(await Read(other, q => Export(q, filter)) == "001,002", "tenant-filter");
Check(await Read(owner, q => Export(q, filter with { Number = "001" })) == "001", "number");
Check(await Read(owner, q => Export(q, filter with { Merchant = "B", Active = false })) == "002", "combined");
// 验证新条件在多种终端上一致，记录实际送入数据库的筛选、排序和投影。
var named = filter with { NamePrefix = "表00" };
var namedPage = await Measure("namedPage", 2, q => q.Page(named, "state", 1, 3));
Check(namedPage.Total == 3 && Numbers(namedPage.Items) == "002,003,004", "named-page");
Check(Numbers((await Measure("namedSlice", 1, q => q.Slice(named, "time", 1, 2))).Items) == "002,003", "named-slice");
Check(await Measure("namedExport", 1, q => Export(q, named)) == "002,003,004", "named-export");
var namedCounts = await Measure("namedSummary", 1, q => q.Summary(named));
Check(namedCounts[true] == 2 && namedCounts[false] == 1, "named-counts");
Check(await Read(a, q => Export(q, named)) == "003,004", "named-merchant");
Check(await Read(a, q => Export(q, named with { Merchant = "B" })) == "", "merchant-intersection");
var next = await Read(owner, q => q.Slice(filter, "state", 1, 2));
Check(next.HasMore && Numbers(next.Items) == "002,001", "stable-state");
var empty = await Measure("empty", 2, q => q.Page(filter, "time", 5, 2));
Check(empty.Total == 4 && empty.Items.Count == 0, "empty-page");
Check(await Read(owner, q => Export(q, new Filter(start.AddDays(1).ToOffset(TimeSpan.FromHours(8)), start.AddDays(2)))) == "004",
    "inclusive-from-exclusive-until");
await Reject<ArgumentOutOfRangeException>(() => Read(owner, q => q.Summary(new Filter(start, start))), "empty-period");
await Reject<ArgumentException>(() => Read(owner, q => q.Page(filter, "private", 1, 2)), "bad-sort");
await Reject<ArgumentOutOfRangeException>(() => Read(owner, q => q.Slice(filter, "time", 1, 501)), "size-limit");
var canceled = new CancellationToken(true);
await Reject<OperationCanceledException>(() => Read(owner, q => q.Page(filter, "time", 1, 2, canceled)), "cancel-page");
await Reject<OperationCanceledException>(() => Read(owner, q => q.Slice(filter, "time", 1, 2, canceled)), "cancel-slice");
await Reject<OperationCanceledException>(() => Read(owner, q => q.Summary(filter, canceled)), "cancel-summary");
await Reject<OperationCanceledException>(() => Read(owner, async q =>
{
    await foreach (var _ in q.Export(filter, "time").WithCancellation(canceled)) { }
    return false;
}), "cancel-stream");
trace.AfterRead = () => { a.CanWrite = false; return Task.CompletedTask; };
await Reject<UnauthorizedAccessException>(() => Rename(a, first, "读取后撤权", 2), "revoked-after-read");
trace.AfterRead = null;
a.CanWrite = true;
Check(await Find(a, first) is { Version: 2 } unchanged && unchanged.Name == (pair[0] ? "东区" : "西区"), "revoked-rollback");

foreach (var (operation, commands) in sql)
{
    foreach (var command in commands)
    {
        Check(command.Contains("WHERE") && command.Contains("\"TenantId\"") && command.Contains("\"Installed\" >=")
            && command.Contains("\"Installed\" <"), operation + "-where");
        if (operation.StartsWith("named", StringComparison.Ordinal)) Check(command.Contains("LIKE"), operation + "-like");
        if (operation.EndsWith("summary", StringComparison.OrdinalIgnoreCase))
            Check(command.Contains("GROUP BY") && command.Contains("count(*)"), operation + "-server-aggregate");
        else if (!command.Contains("count(*)"))
        {
            var columns = command.Split('\n')[0];
            Check(columns.Split(',').Length == 5 && !columns.Contains("Version") && !columns.Contains("TenantId")
                && command.Contains("ORDER BY") && command.Contains(", m.\"Number\""), operation + "-projection");
            if (!operation.EndsWith("export", StringComparison.OrdinalIgnoreCase))
                Check(command.Contains("LIMIT") && command.Contains("OFFSET"), operation + "-server-page");
        }
    }
}
Console.WriteLine("档案黑盒通过 " + cases.Count);
await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(new { cases, sql, writeSql, schemaMs, firstMs, elapsedMs = clock.Elapsed.TotalMilliseconds }));
