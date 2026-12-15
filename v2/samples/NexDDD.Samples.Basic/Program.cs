using Company.NexDDD.Ids;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Identity;
using NexDDD.Samples.Basic.Products;
using NexDDD.Validation;

var services = new ServiceCollection();
services.AddScoped<Catalog>();
services.AddNexDDD().AddHandlersFrom(typeof(CreateProduct).Assembly).AddValidation()
    .AddCompanyIds().AddCompanyIds("preview").RequireProvider<IIdGenerator<long>>("preview");
await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
host.ValidateNexDDD();
await using var scope = host.CreateAsyncScope();
var sp = scope.ServiceProvider;
var dispatcher = sp.GetRequiredService<IDispatcher>();
var id = await dispatcher.SendAsync(new CreateProduct("水表", [new Detail(1)]));
var name = await dispatcher.QueryAsync(new GetProduct(id));
if (name != "水表" || sp.GetRequiredService<Catalog>().Indexed.Single() != id)
    throw new InvalidOperationException("商品查询或后续事件处理失败。");
Console.WriteLine($"已创建商品 {id}，查询结果为{name}。");
if (await sp.GetProvider<IIdGenerator<long>>().NextAsync() != 1 ||
    await sp.GetProvider<IIdGenerator<long>>("preview").NextAsync() != 1)
    throw new InvalidOperationException("生成器实例未隔离。");
try
{
    await dispatcher.SendAsync(new CreateProduct("", [new Detail(1), new Detail(0)]));
    throw new InvalidOperationException("非法输入未拦截。");
}
catch (InputValidationException ex) when (ex.Errors.Count == 2 && ex.Errors.Any(e => e.Path == "Items[1].Amount"))
{
    Console.WriteLine(string.Join(", ", ex.Errors.Select(e => e.Path)));
}
