# 用 HTTP 创建和查询商品

[返回使用指南](../../../v2/README.md) · [上一步，命令与查询](inventory.md) · [下一步，数据库与事务](persistence.md)

想从空的 Web 项目开始写代码，请先看[创建博客 API](02-getting-started.md)。本篇使用已有商品接口练习嵌套输入验证和 HTTP 错误处理。

[Basic.Api](../../../v2/samples/NexDDD.Samples.Basic.Api/Program.cs) 在本机提供两个商品接口。它与控制台 Basic 共用[商品聚合](../../../v2/samples/NexDDD.Samples.Basic/Products/Product.cs)和[处理器](../../../v2/samples/NexDDD.Samples.Basic/Products/Handlers.cs)。不需要数据库或登录，限本机练习。

## 终端一，启动服务

从仓库根目录执行。`--no-launch-profile` 跳过 IDE 启动配置，使两个终端使用同一个地址。如果 5188 已占用，请同步修改服务与请求端口。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Basic.Api -c Release --no-launch-profile -- --urls http://127.0.0.1:5188
```

看到 `Now listening on: http://127.0.0.1:5188` 后保持终端开启。商品保存在当前进程的 `Catalog` 中，各请求共享这份目录。按 Ctrl+C 停止服务后数据清空。

## 终端二，先创建再查询

选择一组命令执行。`POST /products` 成功返回 HTTP 200，响应体是一个 JSON 字符串，内容为新商品的 GUID。将该值放到 `GET /products/{id}` 的路径中，响应体是 `"水表"`。

### PowerShell 7

```powershell
$base = 'http://127.0.0.1:5188'
$json = '{"name":"水表","items":[{"amount":3}]}'
$id = Invoke-RestMethod "$base/products" -Method Post -ContentType 'application/json; charset=utf-8' -Body $json
$id
Invoke-RestMethod "$base/products/$id"
```

### Bash 与 curl

下面用 JSON 转义 `\u6c34\u8868` 表示“水表”，避免某些 Windows 终端把中文参数按本地编码传给 curl。

```bash
base=http://127.0.0.1:5188
result=$(curl -fsS "$base/products" -H 'Content-Type: application/json' \
  -d '{"name":"\u6c34\u8868","items":[{"amount":3}]}') &&
id=$(printf '%s' "$result" | tr -d '"') &&
curl -sSi "$base/products/$id"
```

PowerShell 自动解析 JSON 字符串。curl 版本去掉 GUID 外的双引号后再拼接路径。不要读取 `data.id`，默认成功响应直接返回结果。

## 让请求失败，查看具体字段

下面把第一项数量改为 0。商品输入要求名称非空，每项数量为 1 到 1000。输入验证失败时处理器不会创建商品。再用一个不存在的标识查询，核对 404。

```powershell
$bad = Invoke-RestMethod "$base/products" -Method Post -ContentType 'application/json; charset=utf-8' -Body '{"name":"水表","items":[{"amount":0}]}' -SkipHttpErrorCheck -StatusCodeVariable status
$status
$bad.code
$bad.errors[0].path
$missing = Invoke-RestMethod "$base/products/00000000-0000-0000-0000-000000000000" -SkipHttpErrorCheck -StatusCodeVariable missingStatus
$missingStatus
$missing.code
```

```bash
curl -sSi "$base/products" -H 'Content-Type: application/json' \
  -d '{"name":"\u6c34\u8868","items":[{"amount":0}]}'
curl -sSi "$base/products/00000000-0000-0000-0000-000000000000"
```

| 请求 | HTTP | 响应中要检查的内容 |
|---|---|---|
| 数量为 0 | 400 | `code` 为 `Input.Invalid`，`errors[0].path` 为 `Items[0].Amount` |
| 格式正确、目录中不存在的 GUID | 404 | `code` 为 `Resource.Missing` |

这两种错误的响应类型为 `application/problem+json`，还带有 `traceId`。客户端按 `code` 判断原因，用字段路径定位表单项，排查日志时保留 `traceId`。格式不匹配的路径可能在路由阶段就被拒绝，因此用有效 GUID 演示资源不存在。

## 把用例接到自己的端点

在 Web 项目中引用 [NexDDD.Web](../../../v2/src/NexDDD.Web/NexDDD.Web.csproj)，并让宿主能访问处理器类型。以下摘自 [BasicApi.Create](../../../v2/samples/NexDDD.Samples.Basic.Api/Program.cs)，省略测试专用的配置回调。`CreateProduct` 和处理器编译在同一程序集，所以这里使用前者定位扫描范围。

```csharp
builder.Services.AddSingleton<Catalog>();
builder.Services.AddNexDDD().AddWeb().AddValidation()
    .AddHandlersFrom(typeof(CreateProduct).Assembly);

var app = builder.Build();
app.UseNexDDD();
app.MapPost("/products", async (CreateProduct request, ICommandDispatcher dispatcher,
    IResponseStrategy response, CancellationToken ct) =>
    response.Success(await dispatcher.SendAsync(request, ct)));
app.MapGet("/products/{id:guid}", async (Guid id, IQueryDispatcher dispatcher,
    IResponseStrategy response, CancellationToken ct) =>
    response.Success(await dispatcher.QueryAsync(new GetProduct(id), ct)));
```

- `AddWeb` 注册主体映射和响应策略。`UseNexDDD` 建立请求上下文，将可识别的异常映射为 HTTP 响应。需要认证时先配置宿主认证并调用 `UseAuthentication()`，参见 [Trading.Api](../../../v2/samples/NexDDD.Samples.Trading.Api/Program.cs)。
- 写端点只接收 `ICommandDispatcher`，读端点只接收 `IQueryDispatcher`。两者都向下传递请求取消信号。库存规则、商品名称校验等业务逻辑留在聚合内。
- 这里的单例目录使用并发集合，适用于本机商品演示。数据库上下文和分发器按作用域解析，不能仿照目录注册成单例。

想核对默认响应和旧客户端的包装响应，可从 `v2` 目录运行以下测试。它会在本机随机端口启动 Kestrel，无需预先启动示例。

```sh
dotnet test tests/NexDDD.Web.Tests -c Release --filter FullyQualifiedName~HttpTests
```

[查看测试断言](../../../v2/tests/NexDDD.Web.Tests/HttpTests.cs) · [查看异常到 HTTP 的映射](../../../v2/src/NexDDD.Web/WebExtensions.cs)
