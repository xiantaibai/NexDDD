using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Authorization;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Idempotency;
using NexDDD.Locking;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Web;

/// <summary>从已通过宿主认证的身份映射真实主体，不从请求头直接创建服务或系统身份。</summary>
public interface IActorMapper
{
    Actor Map(ClaimsPrincipal principal);
}

/// <summary>默认只识别已登录用户，认证后缺少唯一标识时拒绝降级。</summary>
internal sealed class UserMapper : IActorMapper
{
    public Actor Map(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            return Actor.Anonymous;
        var id = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? identity.FindFirst("sub")?.Value;
        return !string.IsNullOrWhiteSpace(id) ? new Actor(ActorKind.User, id) : throw new UnauthorizedAccessException();
    }
}

/// <summary>为宿主提供可替换的成功结果和已脱敏错误输出。</summary>
public interface IResponseStrategy
{
    IResult Success<T>(T value);
    IResult Failure(ProblemDetails problem);
}

/// <summary>成功时直接返回业务数据，失败时遵循问题详情协议和实际状态码。</summary>
public sealed class ProblemResponse : IResponseStrategy
{
    public IResult Success<T>(T value) => Results.Ok(value);
    public IResult Failure(ProblemDetails problem) => Results.Problem(problem);
}

/// <summary>为迁移中的客户端显式提供包裹式响应，同时保留真实失败状态。</summary>
public sealed class LegacyResponse : IResponseStrategy
{
    public IResult Success<T>(T value) => Results.Ok(new { success = true, data = value });
    public IResult Failure(ProblemDetails problem) => Results.Json(new
    {
        success = false, code = problem.Extensions["code"], message = problem.Title,
        traceId = problem.Extensions["traceId"]
    }, statusCode: problem.Status);
}

/// <summary>在认证后建立请求范围，将公开错误映射到 HTTP，内部消息和参数不进入响应。</summary>
public static class WebExtensions
{
    public static INexDddBuilder AddWeb(this INexDddBuilder builder)
    {
        builder.Services.TryAddScoped<IActorMapper, UserMapper>();
        builder.Services.TryAddScoped<IResponseStrategy, ProblemResponse>();
        return builder;
    }

    public static IApplicationBuilder UseNexDDD(this IApplicationBuilder app, bool resolveTenant = false) =>
        app.Use(async (http, next) =>
        {
            var services = http.RequestServices;
            var trace = Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier;
            try
            {
                var actor = services.GetRequiredService<IActorMapper>().Map(http.User);
                using var identity = services.GetRequiredService<IActorScope>().Enter(actor, trace);
                using var tenant = resolveTenant ? services.GetRequiredService<ITenantScope>().Resolve() : null;
                await next(http);
            }
            catch (Exception ex) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.Clear();
                var strategy = services.GetRequiredService<IResponseStrategy>();
                await strategy.Failure(Describe(ex, trace)).ExecuteAsync(http);
            }
        });

    public static RouteHandlerBuilder RequirePermission(this RouteHandlerBuilder endpoint, string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return endpoint.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.RequestServices.GetService<IPermissionChecker>() is not { } checker ||
                !await checker.AllowsAsync(permission, http.RequestAborted))
                throw new UnauthorizedAccessException();
            return await next(context);
        });
    }

    private static ProblemDetails Describe(Exception error, string trace)
    {
        var (status, code, title) = error switch
        {
            InputValidationException => (400, "Input.Invalid", "输入验证失败。"),
            BadHttpRequestException => (400, "Input.Malformed", "请求格式错误。"),
            UnauthorizedAccessException => (403, "Access.Denied", "没有访问权限。"),
            EntityNotFoundException => (404, "Resource.Missing", "找不到资源。"),
            LockUnavailableException => (409, "Lock.Busy", "操作资源正在使用。"),
            ConcurrencyConflictException => (409, "Concurrency.Conflict", "数据已变更。"),
            CommitOutcomeUnknownException => (503, "Commit.Unknown", "提交结果待核实。"),
            IdempotencyException { Status: ClaimStatus.Uncertain } => (503, "Idempotency.Uncertain", "处理结果待核实。"),
            IdempotencyException e => (409, e.Code, "请求状态冲突。"),
            BulkWriteException => (409, "Bulk.Conflict", "批量操作未完成。"),
            DomainException e => (422, e.Error.Code, e.Error.DefaultMessage),
            _ => (500, "Server.Error", "服务暂时无法完成请求。")
        };
        var problem = new ProblemDetails { Status = status, Title = title };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = trace;
        if (error is InputValidationException validation)
            problem.Extensions["errors"] = validation.Errors.Select(x => new { x.Path, x.Code }).ToArray();
        return problem;
    }
}
