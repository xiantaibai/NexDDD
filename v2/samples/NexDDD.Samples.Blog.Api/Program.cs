using System.Collections.Concurrent;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Validation;
using NexDDD.Web;

var app = BlogApi.Create(args);
await app.RunAsync();

/// <summary>组装博客接口，供本地启动和端到端测试共用同一条请求路径。</summary>
public static class BlogApi
{
    /// <summary>注册处理器和内存读模型并映射路由，宿主负责启动和释放应用。</summary>
    /// <param name="args">传给 Web 宿主的参数，测试时用回环地址和临时端口。</param>
    /// <returns>已检查管线配置、尚未开始监听的应用。配置无效时在启动前抛出异常。</returns>
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton<ConcurrentDictionary<Guid, BlogDto>>();
        builder.Services.AddNexDDD()
            .AddWeb()
            .AddValidation()
            .AddHandlersFrom(typeof(CreateBlogHandler).Assembly);

        var app = builder.Build();
        app.Services.ValidateNexDDD();
        app.UseNexDDD();

        // 两个端点只转发请求，处理器共享本次 HTTP 请求的作用域和取消信号。
        app.MapPost("/blogs", async (CreateBlogCommand command, ICommandDispatcher dispatcher,
            IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.SendAsync(command, ct)));

        app.MapGet("/blogs/{id:guid}", async (Guid id, IQueryDispatcher dispatcher,
            IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.QueryAsync(new GetBlogQuery(id), ct)));

        return app;
    }
}
