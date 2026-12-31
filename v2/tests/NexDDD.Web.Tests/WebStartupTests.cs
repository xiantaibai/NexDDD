using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Validation;
using NexDDD.Web;

namespace NexDDD.Web.Tests;

/// <summary>通过真实 Web 宿主验证启动错误、模型绑定失败和业务响应的边界。</summary>
public sealed class WebStartupTests
{
    /// <summary>后台服务沿用同一标记类型即可完成查询与校验，避免依赖 Web 或扫描其他程序集。</summary>
    /// <returns>校验合法查询、错误输入与未启用的 Web 响应服务。</returns>
    [Fact]
    public async Task CoreShortcutFindsValidatedQueriesWithoutWebServices()
    {
        var services = new ServiceCollection();
        Assert.Same(services, services.AddNexDDD<WebStartupTests>().Services);
        await using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        Assert.Null(scope.ServiceProvider.GetService<IResponseStrategy>());
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal("测试", await dispatcher.QueryAsync(new NameQuery("测试")));
        await Assert.ThrowsAsync<InputValidationException>(() => dispatcher.QueryAsync(new NameQuery("")));
        Assert.DoesNotContain(services, d => !d.IsKeyedService && d.ImplementationType?.Assembly == typeof(BasicApi).Assembly);
    }

    /// <summary>只注册 Core 就接入 Web 中间件时，错误应同时给出首次接入和已有注册的修复方法。</summary>
    /// <returns>在开始监听前捕获启动错误并释放应用。</returns>
    [Fact]
    public async Task MissingWebModulePointsToBothRegistrationPaths()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddNexDDD<WebStartupTests>();
        await using var app = builder.Build();
        var error = Assert.Throws<InvalidOperationException>(() => app.UseNexDDD());
        Assert.Equal("NEX1201", error.Data["NexDDD.Code"]);
        Assert.Contains("AddNexDDDWeb<TMarker>()", error.Message);
        Assert.Contains("AddWeb()", error.Message);
    }

    /// <summary>一行注册应保留自定义响应、仅发现指定程序集内的处理器并默认启用输入检查。</summary>
    /// <returns>验证正确请求和不合法请求均使用真实管线的任务。</returns>
    [Fact]
    public async Task ShortcutScansOnlyMarkedAssemblyAndEnablesValidation()
    {
        var services = new ServiceCollection();
        services.AddScoped<IResponseStrategy, LegacyResponse>();
        var builder = services.AddNexDDDWeb<WebStartupTests>();
        Assert.Same(services, builder.Services);
        using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        using var scope = host.CreateScope();
        Assert.IsType<LegacyResponse>(scope.ServiceProvider.GetRequiredService<IResponseStrategy>());
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        Assert.Equal("示例", await dispatcher.QueryAsync(new NameQuery("示例")));
        await Assert.ThrowsAsync<InputValidationException>(() => dispatcher.QueryAsync(new NameQuery("")));
        Assert.DoesNotContain(services, d => !d.IsKeyedService && d.ImplementationType?.Assembly == typeof(BasicApi).Assembly);
    }

    /// <summary>在标记程序集内部声明一个必填字段查询。</summary>
    /// <param name="Name">输入名称，空字符串应被管线拒绝。</param>
    private sealed record NameQuery([property: System.ComponentModel.DataAnnotations.Required] string Name) : IQuery<string>;

    /// <summary>显式注册 Web 时只提示遗漏，不私自启用验证，快捷注册则无需重复启用。</summary>
    [Fact]
    public void ManualValidationHasActionableWarning()
    {
        var services = new ServiceCollection();
        var registration = services.AddNexDDD().AddWeb().AddHandler<Names>();
        var messages = new List<string>();
        using var manual = services.BuildServiceProvider();
        manual.ValidateNexDDD(messages.Add);
        var warning = Assert.Single(messages);
        Assert.Contains("NEX1007", warning);
        Assert.Contains(nameof(NameQuery), warning);
        Assert.Contains("AddValidation", warning);
        registration.AddValidation();
        Assert.Throws<InvalidOperationException>(() => registration.AddValidation());
        using var validated = services.BuildServiceProvider();
        validated.ValidateNexDDD(messages.Add);
        Assert.Single(messages);
    }

    /// <summary>回传输入，用于验证扫描可发现非公开的业务处理器。</summary>
    private sealed class Names : IQueryHandler<NameQuery, string>
    {
        /// <summary>只返回已经通过输入校验的名称。</summary>
        public Task<string> HandleAsync(NameQuery query, CancellationToken ct) => Task.FromResult(query.Name);
    }

    /// <summary>无需显式调用校验方法，Web 宿主也应在开始接收流量前报告缺少的依赖。</summary>
    /// <returns>确认启动失败并释放宿主的任务。</returns>
    [Fact]
    public async Task MissingProviderStopsStartup()
    {
        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        builder.Services.AddNexDDD().AddWeb().RequireProvider<IFormatProvider>("unknown");
        await using var app = builder.Build();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            app.UseNexDDD();
            await app.StartAsync();
        });
        Assert.Contains("unknown", error.Message);
    }

    /// <summary>比较两种响应策略的绑定错误，拒绝回显用户输入或覆盖业务设置的响应体。</summary>
    /// <param name="legacy">选择旧版响应格式。</param>
    /// <returns>验证 JSON 错误与媒体类型错误的任务。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedBodyUsesTheSelectedResponse(bool legacy)
    {
        await using var app = BasicApi.Create(["--urls", "http://127.0.0.1:0"], services =>
        {
            if (legacy) services.AddScoped<IResponseStrategy, LegacyResponse>();
        });
        app.MapGet("/custom", () => Microsoft.AspNetCore.Http.Results.BadRequest("业务自定义"));
        await app.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var body in new[] { "{\"name\":", "{\"name\":123,\"private\":true}", "" })
        {
            using var response = await client.PostAsync("/products", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Input.Malformed", result.GetProperty("code").GetString());
            Assert.False(string.IsNullOrEmpty(result.GetProperty("traceId").GetString()));
            Assert.DoesNotContain("private", result.GetRawText());
        }
        using var media = await client.PostAsync("/products", new StringContent("text"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, media.StatusCode);
        Assert.Equal("Input.UnsupportedMediaType", (await media.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var custom = await client.GetAsync("/custom");
        Assert.Equal("业务自定义", await custom.Content.ReadFromJsonAsync<string>());
    }
}
