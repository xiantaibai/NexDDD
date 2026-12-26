using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace NexDDD.Web.Tests;

/// <summary>用本机随机端口复现快速开始中的两次请求和三种失败，不需要外部存储。</summary>
public sealed class BlogQuickstartTests
{
    /// <summary>核对创建结果、事件生成的快照、输入错误、业务保留字与缺失资源。</summary>
    /// <returns>所有请求和响应检查结束后释放客户端及应用，任一步骤不符都会使测试失败。</returns>
    [Fact]
    public async Task CreateAndQueryBlogThroughTheDocumentedEndpoints()
    {
        await using var app = BlogApi.Create(["--urls", "http://127.0.0.1:0"]);
        await app.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            { BaseAddress = new Uri(app.Urls.Single()) };
        using var created = await client.PostAsJsonAsync("/blogs", new { name = "  开发笔记  ", code = "dev-notes" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = await created.Content.ReadFromJsonAsync<Guid>();
        Assert.NotEqual(Guid.Empty, id);

        // 只有领域事件订阅者写入读模型，跨请求读回还可以发现遗漏的事件登记。
        var blog = await client.GetFromJsonAsync<JsonElement>($"/blogs/{id}");
        Assert.Equal(id, blog.GetProperty("id").GetGuid());
        Assert.Equal("开发笔记", blog.GetProperty("name").GetString());
        Assert.Equal("dev-notes", blog.GetProperty("code").GetString());

        using var bad = await client.PostAsJsonAsync("/blogs", new { name = "", code = "dev-notes" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var validation = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Input.Invalid", validation.GetProperty("code").GetString());
        Assert.Equal("Name", validation.GetProperty("errors")[0].GetProperty("path").GetString());

        using var reserved = await client.PostAsJsonAsync("/blogs", new { name = "开发笔记", code = "admin" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reserved.StatusCode);
        var domain = await reserved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Blog.ReservedCode", domain.GetProperty("code").GetString());

        using var missing = await client.GetAsync($"/blogs/{Guid.Empty}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var error = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Resource.Missing", error.GetProperty("code").GetString());
    }
}
