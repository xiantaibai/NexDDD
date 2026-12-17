if (args is ["unique", var result]) { await IndexRace.Run(result); return; }
if (args is ["smoke" or "comparison", var raw]) { await Comparison.Run(raw, args[0] == "smoke"); return; }
if (args is ["writer", var mode, var dir]) { await Writers.Child(mode, dir); return; }
if (args is ["limits", var path])
{
    var limits = await LimitChecks.Run();
    using var server = Create();
    var admin = new Client(server);
    await Book.Init(admin);
    await Start(server);
    var processes = await Writers.CheckProcesses(admin);
    await server.StopAsync();
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { limits, processes }));
    return;
}
if (args is ["pending", var identity, var value])
{
    using var endpoint = Create(subscribe: false);
    await Review.CreatePending(new Client(endpoint), Guid.Parse(identity), JsonSerializer.Deserialize<Payment>(value)!);
    Environment.Exit(73);
}
if (args is ["decide" or "apply" or "audit", var id])
{
    using var reviewer = Create(subscribe: false);
    await Review.Step(new Client(reviewer), Guid.Parse(id), args[0]);
    return;
}
if (args is not ["functional", var output]) throw new ArgumentException("指定隔离验证模式及结果文件");
using var host = Create();
var client = new Client(host);
await Book.Init(client);
await Book.Seed(client, 11, 701, 702, 703, 704);
await Book.Seed(client, 22, 801, 802);
var opening = await Book.Balances();
await Start(host);
var evidence = await Scenarios.Run(client, opening);
await host.StopAsync();
await File.WriteAllTextAsync(output, JsonSerializer.Serialize(evidence));
Console.WriteLine("独立应用逐笔核对通过");
