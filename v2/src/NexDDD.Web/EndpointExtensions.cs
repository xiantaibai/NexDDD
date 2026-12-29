using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using NexDDD.Dispatching;

namespace NexDDD.Web;

/// <summary>为标准的单次分发端点绑定请求，保留宿主的授权、过滤器、响应协议和取消信号。</summary>
public static class EndpointExtensions
{
    /// <summary>将请求正文绑定到命令，在当前请求作用域执行写入，异常交给框架中间件处理。</summary>
    /// <typeparam name="TCommand">从 JSON 正文读取的命令。</typeparam>
    /// <typeparam name="TResult">命令成功时返回的业务结果。</typeparam>
    /// <param name="endpoints">应用或路由分组。</param>
    /// <param name="pattern">提交命令使用的路由模式。</param>
    /// <returns>可继续配置权限、过滤器及响应元数据的端点。</returns>
    public static RouteHandlerBuilder MapCommand<TCommand, TResult>(this IEndpointRouteBuilder endpoints, string pattern)
        where TCommand : ICommand<TResult> =>
        endpoints.MapPost(pattern, async ([FromBody] TCommand command, [FromServices] ICommandDispatcher dispatcher,
            [FromServices] IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.SendAsync(command, ct))).Produces<TResult>();

    /// <summary>根据路由和查询字符串构造扁平查询对象，使用当前请求的响应策略返回读取结果。</summary>
    /// <typeparam name="TQuery">满足 Minimal API 参数绑定约定的查询类型。</typeparam>
    /// <typeparam name="TResult">查询成功时返回的业务结果。</typeparam>
    /// <param name="endpoints">应用或路由分组。</param>
    /// <param name="pattern">读取数据的路由模式，参数名与查询成员对应。</param>
    /// <returns>可继续配置权限、过滤器及响应元数据的端点。</returns>
    public static RouteHandlerBuilder MapQuery<TQuery, TResult>(this IEndpointRouteBuilder endpoints, string pattern)
        where TQuery : IQuery<TResult> =>
        endpoints.MapGet(pattern, async ([AsParameters] TQuery query, [FromServices] IQueryDispatcher dispatcher,
            [FromServices] IResponseStrategy response, CancellationToken ct) =>
            response.Success(await dispatcher.QueryAsync(query, ct))).Produces<TResult>();
}
