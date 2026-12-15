using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Samples.Basic.Products;
using NexDDD.Validation;
using NexDDD.Web;

var app = BasicApi.Create(args);
await app.RunAsync();

/// <summary>在本机演示商品创建与查询，允许测试替换响应策略。</summary>
public static class BasicApi
{
    public static WebApplication Create(string[] args, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton<Catalog>();
        builder.Services.AddNexDDD().AddWeb().AddValidation().AddHandlersFrom(typeof(CreateProduct).Assembly);
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseNexDDD();
        app.MapPost("/products", async (CreateProduct request, ICommandDispatcher dispatcher, IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.SendAsync(request, ct)));
        app.MapGet("/products/{id:guid}", async (Guid id, IQueryDispatcher dispatcher, IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.QueryAsync(new GetProduct(id), ct)));
        return app;
    }
}
