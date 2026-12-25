using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.Samples.Inventory.Application;
using NexDDD.Samples.Inventory.Domain;
using NexDDD.Validation;

// 本例只管理一份库存。同一作用域中的命令和查询共享库存与台账，重新运行会恢复初始值。
var services = new ServiceCollection();
services.AddScoped(_ => new Stock(id: 1, available: 10));
services.AddScoped<List<StockIssued>>();
services.AddNexDDD()
    .AddValidation()
    .AddHandler<IssueHandler>()
    .AddHandler<RecordIssue>()
    .AddHandler<GetStockHandler>();

await using var host = services.BuildServiceProvider(new ServiceProviderOptions
{
    ValidateScopes = true,
    ValidateOnBuild = true
});
host.ValidateNexDDD();
await using var scope = host.CreateAsyncScope();
var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

var initial = await dispatcher.QueryAsync(new GetStock());
var remaining = await dispatcher.SendAsync(new IssueStock(3));
var current = await dispatcher.QueryAsync(new GetStock());
if (initial != new StockSummary(10, 0) || remaining != 7 || current != new StockSummary(7, 3))
    throw new InvalidOperationException("领用后的库存与事件台账不一致。");
Console.WriteLine($"期初 {initial.Available} 只，领用 {current.Issued} 只，剩余 {remaining} 只。");

// 零只在输入管线被拦截，八只通过输入验证后才会触发库存不足的领域规则。
try
{
    await dispatcher.SendAsync(new IssueStock(0));
    throw new InvalidOperationException("输入验证未拦截零数量。");
}
catch (InputValidationException ex) when (ex.Errors is [{ Path: nameof(IssueStock.Quantity) }])
{
    Console.WriteLine($"领用 0 只，输入错误字段为 {ex.Errors[0].Path}。");
}

try
{
    await dispatcher.SendAsync(new IssueStock(8));
    throw new InvalidOperationException("库存不足时仍允许领用。");
}
catch (DomainException ex) when (ex.Error.Code == "Stock.Insufficient")
{
    Console.WriteLine($"领用 8 只，业务错误码为 {ex.Error.Code}。");
}

var final = await dispatcher.QueryAsync(new GetStock());
if (final != current)
    throw new InvalidOperationException("失败的领用改变了库存或台账。");
Console.WriteLine($"再次查询，剩余 {final.Available} 只，累计领用 {final.Issued} 只。");
