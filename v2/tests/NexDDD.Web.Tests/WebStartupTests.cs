using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Web;

namespace NexDDD.Web.Tests;

/// <summary>通过真实 Web 宿主验证启动错误、模型绑定失败和业务响应的边界。</summary>
public sealed class WebStartupTests
{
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
