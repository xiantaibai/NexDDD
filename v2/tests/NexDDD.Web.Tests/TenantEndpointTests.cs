using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Web;

namespace NexDDD.Web.Tests;

/// <summary>用真实回环请求检查身份、候选租户、端点绑定、权限与业务处理之间的边界。</summary>
public sealed class TenantEndpointTests
{
    /// <summary>手工切换可以不安装解析器，开启自动解析后必须在开始监听前发现遗漏。</summary>
    /// <returns>关闭用于检查配置的临时宿主。</returns>
    [Fact]
    public async Task AutomaticResolutionRequiresResolver()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddNexDDD().AddWeb().AddMultiTenancy<Membership>((_, _) => null);
        await using var app = builder.Build();
        var error = Assert.Throws<InvalidOperationException>(() => app.UseNexDDD(resolveTenant: true));
        Assert.Contains("NEX1203", error.Message);
        Assert.Contains(nameof(ITenantResolver), error.Message);
        app.UseNexDDD();
    }

    /// <summary>已认证成员只能进入其所属租户，候选缺失、冲突或未授权均不得执行端点。</summary>
    /// <returns>等待回环请求完成并释放宿主。</returns>
    [Fact]
    public async Task TenantEndpointsHonorBindingAccessAndCancellation()
    {
        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ITenantResolver, FromClaim>();
        builder.Services.AddScoped<ITenantResolver, FromQuery>();
        builder.Services.AddScoped<IResponseStrategy, LegacyResponse>();
        builder.Services.AddNexDDD().AddWeb().AddMultiTenancy<Membership>((_, _) => null).AddHandler<Handler>();
        await using var app = builder.Build();
        // 只在测试宿主构造固定的认证结果，业务端点不接受外部指定的用户标识。
        app.Use(async (http, next) =>
        {
            if (http.Request.Path != "/guest")
                http.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", "reader"), new Claim("tenant", "7")], "test"));
            await next(http);
        });
        app.UseNexDDD(resolveTenant: true);
        var group = app.MapGroup("/api");
        group.MapQuery<Read, string>("/items/{id:int}");
        group.MapCommand<Write, string>("/items");
        group.MapCommand<Write, string>("/restricted").RequirePermission("missing");
        app.MapGet("/guest", () => "禁止匿名访问");
        await app.StartAsync();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints);
        Assert.Contains(endpoints, e => e.Metadata.GetMetadata<IProducesResponseTypeMetadata>()?.Type == typeof(string));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        var read = await client.GetFromJsonAsync<JsonElement>("/api/items/42?label=hello&tenant=7");
        Assert.Equal("7/42/hello", read.GetProperty("data").GetString());
        using var written = await client.PostAsJsonAsync("/api/items", new Write("ok"));
        Assert.Equal("7/ok", (await written.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetString());
        using var denied = await client.PostAsJsonAsync("/api/restricted", new Write("blocked"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        foreach (var path in new[] { "/api/items/1?tenant=8&label=a", "/guest", "/guest?tenant=7", "/guest?tenant=9" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("Access.Denied", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
    }

    /// <summary>将路径中的商品编号和查询字符串中的标签绑定成一个请求。</summary>
    /// <param name="Id">路径中的商品标识。</param>
    /// <param name="Label">查询字符串中的标签。</param>
    public sealed record Read(int Id, string Label) : IQuery<string>;

    /// <summary>从请求正文接收待写入的标签。</summary>
    /// <param name="Label">客户端输入的标签。</param>
    public sealed record Write(string Label) : ICommand<string>;

    /// <summary>通过只读租户上下文检查端点传入的已授权范围。</summary>
    /// <param name="tenant">当前请求的已解析租户。</param>
    private sealed class Handler(ICurrentTenant tenant) : IQueryHandler<Read, string>, ICommandHandler<Write, string>
    {
        /// <summary>回显查询的两个绑定参数和租户，要求传递可取消的请求令牌。</summary>
        public Task<string> HandleAsync(Read query, CancellationToken ct)
        {
            Assert.True(ct.CanBeCanceled);
            return Task.FromResult($"{tenant.RequireId()}/{query.Id}/{query.Label}");
        }

        /// <summary>检查正文和取消信号已传入当前租户的写入处理器。</summary>
        public Task<string> HandleAsync(Write command, CancellationToken ct)
        {
            Assert.True(ct.CanBeCanceled);
            return Task.FromResult($"{tenant.RequireId()}/{command.Label}");
        }
    }

    /// <summary>提取已认证身份中声明的候选租户。</summary>
    /// <param name="http">当前请求的访问入口。</param>
    private sealed class FromClaim(IHttpContextAccessor http) : ITenantResolver
    {
        /// <summary>没有租户声明时不提供候选，权限由成员策略单独判断。</summary>
        public TenantScope? Resolve() => long.TryParse(http.HttpContext?.User.FindFirst("tenant")?.Value, out var id)
            ? TenantScope.For(id) : null;
    }

    /// <summary>为测试提供第二个独立候选，不能赋予调用者额外权限。</summary>
    /// <param name="http">提供查询参数的当前请求。</param>
    private sealed class FromQuery(IHttpContextAccessor http) : ITenantResolver
    {
        /// <summary>有显式目标时返回候选范围，和身份声明冲突时由租户管理器拒绝。</summary>
        public TenantScope? Resolve() => long.TryParse(http.HttpContext?.Request.Query["tenant"].ToString(), out var id)
            ? TenantScope.For(id) : null;
    }

    /// <summary>仅允许指定的已认证用户访问其所属租户。</summary>
    private sealed class Membership : ITenantAccess
    {
        /// <summary>同时匹配主体类型、用户标识和目标租户，缺一即拒绝。</summary>
        public bool CanEnter(Actor actor, TenantScope target) =>
            actor is { Kind: ActorKind.User, Id: "reader" } && target == TenantScope.For(7);
    }
}
