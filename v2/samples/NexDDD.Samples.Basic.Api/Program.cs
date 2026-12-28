using NexDDD.Dispatching;
using NexDDD.Samples.Basic.Products;
using NexDDD.Web;

var app = BasicApi.Create(args);
await app.RunAsync();

/// <summary>在本机演示商品创建与查询，允许测试替换响应策略。</summary>
public static class BasicApi
{
    /// <summary>登记商品用例和本地接口，测试可在启动校验之前替换响应策略。</summary>
    /// <param name="args">Web 宿主启动参数。</param>
    /// <param name="configure">可选的测试服务配置。</param>
    /// <returns>等待调用方启动和释放的应用。</returns>
    public static WebApplication Create(string[] args, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton<Catalog>();
        builder.Services.AddNexDDDWeb<CreateProduct>();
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
