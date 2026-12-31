using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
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
    /// <summary>将宿主认证结果转换为应用主体，身份不可信时应拒绝访问。</summary>
    Actor Map(ClaimsPrincipal principal);
}

/// <summary>默认只识别已登录用户，认证后缺少唯一标识时拒绝降级。</summary>
internal sealed class UserMapper : IActorMapper
{
    /// <summary>未认证时返回匿名主体，已认证但缺少稳定标识时拒绝请求。</summary>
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
    /// <summary>把已完成的业务结果转换成成功响应。</summary>
    IResult Success<T>(T value);
    /// <summary>把已脱敏的问题详情转换成错误响应，保留原始失败状态码。</summary>
    IResult Failure(ProblemDetails problem);
}

/// <summary>成功时直接返回业务数据，失败时遵循问题详情协议和实际状态码。</summary>
public sealed class ProblemResponse : IResponseStrategy
{
    /// <summary>将业务值以状态码 200 直接写入响应。</summary>
    public IResult Success<T>(T value) => Results.Ok(value);
    /// <summary>按问题详情协议输出状态、错误码及追踪标识。</summary>
    public IResult Failure(ProblemDetails problem) => Results.Problem(problem);
}

/// <summary>为迁移中的客户端显式提供包裹式响应，同时保留真实失败状态。</summary>
public sealed class LegacyResponse : IResponseStrategy
{
    /// <summary>将成功数据放入旧版客户端期望的包裹对象。</summary>
    public IResult Success<T>(T value) => Results.Ok(new { success = true, data = value });
    /// <summary>为旧版客户端重排错误字段，使用真实 HTTP 错误状态。</summary>
    public IResult Failure(ProblemDetails problem) => Results.Json(new
    {
        success = false, code = problem.Extensions["code"], message = problem.Title,
        traceId = problem.Extensions["traceId"]
    }, statusCode: problem.Status);
}

/// <summary>在认证后建立请求范围，将公开错误映射到 HTTP，内部消息和参数不进入响应。</summary>
public static class WebExtensions
{
    /// <summary>一次注册 Core、Web 默认响应、输入验证和指定程序集的处理器。宿主启动时自动检查配置。</summary>
    /// <typeparam name="TMarker">应用处理器所在程序集中的标记类型，其他程序集需显式追加。</typeparam>
    /// <param name="services">宿主服务集合，不会创建额外容器。</param>
    /// <returns>可继续登记数据访问等能力的构建器。重复启用验证或重复登记处理器会提示冲突。</returns>
    public static INexDddBuilder AddNexDDDWeb<TMarker>(this IServiceCollection services) =>
        services.AddNexDDD<TMarker>().AddWeb();

    /// <summary>登记默认身份映射、响应协议与宿主启动检查，保留调用方已选的实现。</summary>
    /// <param name="builder">已注册 Core 的应用构建器。</param>
    /// <returns>同一个构建器，供继续选择可选模块。</returns>
    public static INexDddBuilder AddWeb(this INexDddBuilder builder)
    {
        builder.Services.TryAddScoped<IActorMapper, UserMapper>();
        builder.Services.TryAddScoped<IResponseStrategy, ProblemResponse>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, StartupValidation>());
        return builder;
    }

    /// <summary>在 Web 主机开始监听之前检查管线及依赖，不创建第二个容器。</summary>
    private sealed class StartupValidation : IStartupFilter
    {
        /// <summary>先检查最终容器，再把中间件构建权交还宿主。错误由启动调用方处理。</summary>
        /// <param name="next">宿主的下一个配置步骤。</param>
        /// <returns>在启动时调用一次的组合步骤。</returns>
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var services = app.ApplicationServices;
            var development = services.GetService<IHostEnvironment>()?.IsDevelopment() == true;
            services.ValidateNexDDD(development ? message =>
                services.GetService<ILogger<StartupValidation>>()?.LogWarning("{NexDDDWarning}", message) : null);
            next(app);
        };
    }

    /// <summary>在认证后进入请求身份和可选租户范围，统一处理尚未发送的错误响应。</summary>
    /// <param name="app">已登记 Web 能力的请求管线。</param>
    /// <param name="resolveTenant">启用时要求已注册多租户模块，范围在请求结束时释放。</param>
    /// <returns>可继续挂接中间件的应用，缺少必要模块时在启动阶段失败。</returns>
    public static IApplicationBuilder UseNexDDD(this IApplicationBuilder app, bool resolveTenant = false)
    {
        var catalog = app.ApplicationServices.GetRequiredService<IServiceProviderIsService>();
        if (!catalog.IsService(typeof(IActorMapper)) || !catalog.IsService(typeof(IResponseStrategy)))
            throw new InvalidOperationException("NEX1201 UseNexDDD 缺少 Web 服务。请在 Build() 前调用 builder.Services.AddNexDDDWeb<TMarker>()，标记类型选用业务处理器。已有 Core 注册时在原构建器上追加 AddWeb()。") { Data = { ["NexDDD.Code"] = "NEX1201" } };
        if (resolveTenant && !catalog.IsService(typeof(ITenantScope)))
            throw new InvalidOperationException("NEX1202 已启用租户解析，请先调用 AddMultiTenancy。") { Data = { ["NexDDD.Code"] = "NEX1202" } };
        if (resolveTenant && !catalog.IsService(typeof(ITenantResolver)))
            throw new InvalidOperationException("NEX1203 自动租户解析需要 ITenantResolver，请登记解析器或关闭 resolveTenant 并显式切换范围。") { Data = { ["NexDDD.Code"] = "NEX1203" } };
        return app.Use(async (http, next) =>
        {
            var services = http.RequestServices;
            var trace = Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier;
            try
            {
                var actor = services.GetRequiredService<IActorMapper>().Map(http.User);
                using var identity = services.GetRequiredService<IActorScope>().Enter(actor, trace);
                using var tenant = resolveTenant ? services.GetRequiredService<ITenantScope>().Resolve() : null;
                await next(http);
                // Minimal API 绑定失败时可以只设置状态码。只补空白响应，已写入的业务内容由端点负责。
                var response = http.Response;
                if (response is { HasStarted: false, StatusCode: 400 or 413 or 415, ContentType: null, ContentLength: null or 0 }
                    && !http.RequestAborted.IsCancellationRequested)
                {
                    response.ContentLength = null;
                    var strategy = services.GetRequiredService<IResponseStrategy>();
                    await strategy.Failure(BindingProblem(response.StatusCode, trace)).ExecuteAsync(http);
                }
            }
            catch (Exception ex) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.Clear();
                var strategy = services.GetRequiredService<IResponseStrategy>();
                var problem = Describe(ex, trace);
                if (problem.Status == 500)
                    services.GetService<ILogger<ProblemResponse>>()?.LogError(
                        "未处理的请求异常 {ErrorType}，框架错误 {FrameworkCode}，追踪 {TraceId}",
                        ex.GetType().FullName, InternalCode(ex), trace);
                await strategy.Failure(problem).ExecuteAsync(http);
            }
        });
    }

    /// <summary>仅记录已知框架诊断编号，业务异常文本与请求数据不会写入日志。</summary>
    /// <param name="error">待分类的异常。</param>
    /// <returns>已登记的内部编号或通用服务错误码。</returns>
    private static string InternalCode(Exception error) =>
        error.Data["NexDDD.Code"] is string code &&
        code is "NEX1001" or "NEX1002" or "NEX1003" or "NEX1004" or "NEX1005" or "NEX1006"
            or "NEX1101" or "NEX1102" or "NEX1201" or "NEX1202" or "NEX1203" ? code : "Server.Error";

    /// <summary>在调用业务端点前核对指定权限，未登记检查器时拒绝访问。</summary>
    /// <param name="endpoint">需要保护的端点。</param>
    /// <param name="permission">非空权限标识。</param>
    /// <returns>已登记权限过滤器的端点。</returns>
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

    /// <summary>根据绑定状态生成统一的错误，不返回原始 JSON、参数值或异常文本。</summary>
    /// <param name="status">请求解析阶段报告的 HTTP 状态。</param>
    /// <param name="trace">请求追踪编号。</param>
    /// <returns>包含稳定错误码的绑定失败响应。</returns>
    private static ProblemDetails BindingProblem(int status, string trace)
    {
        var (code, title) = status switch
        {
            413 => ("Input.TooLarge", "请求体过大。"),
            415 => ("Input.UnsupportedMediaType", "不支持的请求内容类型。"),
            _ => ("Input.Malformed", "请求格式错误。")
        };
        return new ProblemDetails { Status = status, Title = title, Extensions = { ["code"] = code, ["traceId"] = trace } };
    }

    /// <summary>按公开错误协议转换业务异常，未知异常只返回通用提示。</summary>
    /// <param name="error">下游抛出的未处理异常。</param>
    /// <param name="trace">请求追踪编号。</param>
    /// <returns>可安全交给响应策略的公开错误。</returns>
    private static ProblemDetails Describe(Exception error, string trace)
    {
        if (error is BadHttpRequestException binding) return BindingProblem(binding.StatusCode, trace);
        var (status, code, title) = error switch
        {
            InputValidationException => (400, "Input.Invalid", "输入验证失败。"),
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
