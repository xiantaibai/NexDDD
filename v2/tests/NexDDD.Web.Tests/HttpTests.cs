using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Authorization;
using NexDDD.Context;
using NexDDD.Dispatching;
using NexDDD.Web;

namespace NexDDD.Web.Tests;

/// <summary>启动真实的本机 Kestrel，验证控制台之外的验证、权限与安全错误协议。</summary>
public sealed class HttpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductApiPreservesHttpStatusAndRedactsUnknownErrors(bool legacy)
    {
        await using var app = BasicApi.Create(["--urls", "http://127.0.0.1:0"], services =>
        {
            if (legacy) services.AddScoped<IResponseStrategy, LegacyResponse>();
        });
        app.MapGet("/forbidden", () => "no").RequirePermission("read");
        app.MapGet("/identity", (ICurrentContext context) => context.Actor.Kind.ToString());
        app.MapGet("/error", (Func<string>)(() => throw new IOException("private-test-detail")));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var created = await client.PostAsJsonAsync("/products", new { name = "水表", items = new[] { new { amount = 3 } } });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var json = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = (legacy ? json.GetProperty("data") : json).GetGuid();
        var product = await client.GetFromJsonAsync<JsonElement>($"/products/{id}");
        Assert.Equal("水表", (legacy ? product.GetProperty("data") : product).GetString());
        Assert.Equal("Anonymous", await client.GetStringAsync("/identity"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/forbidden")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/products/{Guid.NewGuid()}")).StatusCode);
        var bad = await client.PostAsJsonAsync("/products", new { name = "表", items = new[] { new { amount = 0 } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        if (!legacy)
        {
            Assert.Equal("application/problem+json", bad.Content.Headers.ContentType?.MediaType);
            Assert.Contains("Items[0].Amount", await bad.Content.ReadAsStringAsync());
        }
        var error = await client.GetAsync("/error");
        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        var details = await error.Content.ReadAsStringAsync();
        Assert.Contains("Server.Error", details);
        Assert.Contains("traceId", details);
        Assert.DoesNotContain("private-test-detail", details);
        Assert.DoesNotContain("IOException", details);
    }
}
