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
    .AddProvider<IIdGenerator<Guid>, GuidGenerator>("random", ServiceLifetime.Singleton).UseCompanyGuids()
    .AddCompanyIds().AddCompanyIds("preview").RequireProvider<IIdGenerator<long>>("preview");
await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
host.ValidateNexDDD();
await using var scope = host.CreateAsyncScope();
var sp = scope.ServiceProvider;
var guids = sp.GetProvider<IIdGenerator<Guid>>();
if (sp.GetServices<IIdGenerator<Guid>>().Count() != 1 || guids is not CompanyGuidGenerator ||
    (await guids.NextAsync()).Version != 7 || (await sp.GetProvider<IIdGenerator<Guid>>("random").NextAsync()).Version != 4)
    throw new InvalidOperationException("默认标识替换影响了命名实现。");
try
{
    await guids.NextAsync(new CancellationToken(true));
    throw new InvalidOperationException("自定义标识生成器未响应取消。");
}
catch (OperationCanceledException cancelled) when (cancelled.CancellationToken.IsCancellationRequested)
{
    Console.WriteLine("自定义标识包已验证默认替换、命名隔离和取消。");
}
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
