using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Validation;
using NexStarter.Products;

var services = new ServiceCollection();
services.AddNexDDD().AddValidation().AddHandler<Catalog>();
services.AddScoped<Dictionary<Guid, string>>();
await using var app = services.BuildServiceProvider(true);
app.ValidateNexDDD();
await using var scope = app.CreateAsyncScope();
var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
var id = await dispatcher.SendAsync(new CreateProduct("水表"));
var product = await dispatcher.QueryAsync(new ProductName(id));
if (product != "水表") throw new InvalidOperationException("商品查询失败。");
Console.WriteLine($"已创建并查询商品 {product}。");
