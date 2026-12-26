# 快速开始 · 用 NexDDD 2.0 创建博客

[使用指南](../../../v2/README.md) · [完整示例](../../../v2/samples/NexDDD.Samples.Blog.Api/) · [下一篇，保存到数据库](blog-persistence.md)

跟着这篇教程做两次请求。先用 `POST /blogs` 创建一篇名为“开发笔记”的博客，再用返回的 ID 调用 `GET /blogs/{id}`。读接口只查领域事件生成的快照，所以第二次请求成功，也就验证了事件处理过程。

## 环境准备

- 仓库源码和 .NET 10 SDK。进入 `v2` 后用 `dotnet --version` 检查，仓库指定 [10.0.405 或同一功能带的更新补丁](../../../v2/global.json)。首次还原需访问 NuGet。
- 打开两个终端。示例只监听本机，未配置登录。数据保存在进程内，停止服务后清空。第一遍无需准备数据库、Redis、Docker 或内部包。

## 先跑通一次

**终端一**从仓库根目录执行，看到 `Now listening on: http://127.0.0.1:5189` 后保持运行。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Blog.Api -c Release --no-launch-profile -- --urls http://127.0.0.1:5189
```

**终端二**任选一组命令。两种写法都先保存创建结果，再拼接查询地址。如果提示端口已被占用，请把启动命令和请求地址中的 `5189` 一起换成其他空闲端口。

### PowerShell 7

```powershell
$base = 'http://127.0.0.1:5189'
$body = '{"name":"  开发笔记  ","code":"dev-notes"}'
$id = Invoke-RestMethod "$base/blogs" -Method Post -ContentType 'application/json; charset=utf-8' -Body $body
$id
Invoke-RestMethod "$base/blogs/$id" | ConvertTo-Json
```

### Bash 和 curl

```bash
base=http://127.0.0.1:5189
result=$(curl -fsS "$base/blogs" -H 'Content-Type: application/json' \
  -d '{"name":"  \u5f00\u53d1\u7b14\u8bb0  ","code":"dev-notes"}') &&
id=$(printf '%s' "$result" | tr -d '"') &&
printf '%s\n' "$id" &&
curl -fsS "$base/blogs/$id"
```

### 核对结果

POST 返回 HTTP 200 和一个 JSON 字符串，例如 `"eda45d65-59b5-4def-8da2-69dfba8ea70b"`。GET 返回 HTTP 200，正文如下。每次新建的 ID 都不同。

```json
{
  "id": "eda45d65-59b5-4def-8da2-69dfba8ea70b",
  "name": "开发笔记",
  "code": "dev-notes"
}
```

检查两件事。两次返回的 ID 应一致，名称两端的空格应已去掉。默认成功响应直接返回业务结果，因此创建后用 `$id` 就能查询，无需取 `data.id`。试完在终端一按 Ctrl+C 停止。

## 创建 Web API 项目

想自己写一遍，可以在新终端从仓库根目录执行以下命令。只在 `v2/artifacts/BlogDemo` 尚不存在时执行。这个练习目录会被 Git 忽略，正式项目请另选目录并相应调整引用路径。

```sh
cd v2
dotnet new web -n BlogDemo -o artifacts/BlogDemo -f net10.0 --no-restore
dotnet add artifacts/BlogDemo/BlogDemo.csproj reference src/NexDDD.Web/NexDDD.Web.csproj
```

`dotnet new web` 创建一个空的 ASP.NET Core 项目。[NexDDD.Web](../../../v2/src/NexDDD.Web/NexDDD.Web.csproj) 已引用 Core。保持终端位于 `v2`，在 `artifacts/BlogDemo` 中按以下顺序编辑四个文件。**同名文件的后续代码块接在已有内容末尾**，到第 6 步再运行。也可以直接打开右侧的完整文件阅读。

| 文件 | 先找哪一行 | 对照源码 |
|---|---|---|
| `Program.cs` | 在哪里注册框架、接收请求 | [启动与路由](../../../v2/samples/NexDDD.Samples.Blog.Api/Program.cs) |
| `CreateBlog.cs` | 谁分配 ID、调用聚合 | [命令与处理器](../../../v2/samples/NexDDD.Samples.Blog.Api/CreateBlog.cs) |
| `Blog.cs` | 为什么不能使用 admin | [聚合根与领域事件](../../../v2/samples/NexDDD.Samples.Blog.Api/Blog.cs) |
| `GetBlog.cs` | 查询的数据从哪里来 | [事件订阅与查询](../../../v2/samples/NexDDD.Samples.Blog.Api/GetBlog.cs) |

> **已有项目模板？** 旧版 `dotnet new tpl` 属于 1.x。2.0 的 `nexddd` 模板提供控制台起点，需要已核验的离线包，见[模板接入](../../development/M10-start.md)。本篇直接引用源码。

## 1. 注册 NexDDD

替换 **Program.cs** 的全部内容。下面使用顶级语句，仓库示例为方便测试把相同的启动步骤放在 `BlogApi.Create` 里。

```csharp
using System.Collections.Concurrent;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Validation;
using NexDDD.Web;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<ConcurrentDictionary<Guid, BlogDto>>();
builder.Services.AddNexDDD()
    .AddWeb()
    .AddValidation()
    .AddHandlersFrom(typeof(CreateBlogHandler).Assembly);

var app = builder.Build();
app.Services.ValidateNexDDD();
app.UseNexDDD();
```

- `AddNexDDD()` 提供分发器、上下文、默认 GUID 生成器等基础服务。`AddHandlersFrom` 只扫描指定程序集，分层后请传入**处理器**所在的程序集。
- `AddValidation()` 启用输入验证。`AddWeb()` 注册 Web 服务，`UseNexDDD()` 在请求中建立上下文并将异常转换为 HTTP 错误。`ValidateNexDDD()` 在启动时检查配置。
- 内存字典是单例，让 POST 和 GET 两个请求能共享同一份快照。请保留分发器、处理器和数据库上下文原有的作用域。

## 2. 创建第一个 Command

新建 **CreateBlog.cs**。命令描述要做的事，`ICommand<Guid>` 表示创建成功后返回一个 GUID。`property:` 把验证注解放到记录的属性上。短码为 3 到 30 位，以小写英文字母开头。

```csharp
using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Identity;

/// <summary>接收创建博客所需的输入，标识由应用分配。</summary>
internal sealed record CreateBlogCommand(
    [property: Required, MaxLength(80)] string Name,
    [property: Required, RegularExpression("[a-z][a-z0-9-]{2,29}")] string Code
) : ICommand<Guid>;
```

## 3. 创建 CommandHandler

继续在 **CreateBlog.cs** 末尾添加。应用层先准备标识，再调用领域方法，最后把带有待处理事件的聚合登记到本次命令的队列里。

```csharp
/// <summary>创建博客聚合，并把它登记为本次命令的领域事件来源。</summary>
internal sealed class CreateBlogHandler(IIdGenerator<Guid> ids, DomainEventQueue events)
    : ICommandHandler<CreateBlogCommand, Guid>
{
    /// <summary>把已验证的输入交给聚合，领域规则不满足时不会登记事件来源。</summary>
    public async Task<Guid> HandleAsync(CreateBlogCommand command, CancellationToken ct)
    {
        var blog = Blog.Create(await ids.NextAsync(ct), command.Name, command.Code);
        events.Track(blog);
        return blog.Id;
    }
}
```

`events.Track(blog)` 让分发器能找到事件。处理器返回 ID 后，外层命令还要等待本地事件处理完成，HTTP 调用方才会收到结果。

## 4. 创建实体和聚合根

新建 **Blog.cs**。短码 `admin` 符合输入格式，但业务上保留给管理入口。即使调用方绕过 HTTP，直接调用 `Blog.Create` 也会触发这条规则。

```csharp
using NexDDD.Domain;

/// <summary>记录创建时已确定的博客信息，使订阅者无需重新查询聚合。</summary>
internal sealed record BlogCreated(Guid Id, string Name, string Code) : IDomainEvent;

/// <summary>维护博客创建规则，区分首次创建和从持久化数据恢复的对象。</summary>
internal sealed class Blog : AggregateRoot<Guid>
{
    /// <summary>初始化已有状态，读取旧数据时不会重复产生创建事件。</summary>
    private Blog(Guid id, string name, string code) : base(id)
        => (Name, Code) = (name, code);

    /// <summary>对外展示的博客名称。</summary>
    public string Name { get; private set; }

    /// <summary>用户选择的博客短码。</summary>
    public string Code { get; private set; }

    /// <summary>校验名称和短码，禁止使用管理入口的保留字，成功后暂存创建事件。</summary>
    public static Blog Create(Guid id, string name, string code)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
            throw new DomainException(new ErrorDefinition("Blog.MissingFields", "名称和短码不能为空。"));
        if (code.Trim().Equals("admin", StringComparison.OrdinalIgnoreCase))
            throw new DomainException(new ErrorDefinition("Blog.ReservedCode", "该短码已保留。"));

        var blog = new Blog(id, name.Trim(), code.Trim());
        blog.Raise(new BlogCreated(id, blog.Name, blog.Code));
        return blog;
    }
}
```

`Raise` 暂存“博客已创建”这一事实。创建事件放在工厂方法里，后面接 EF Core 时，从数据库读取已有博客就不会再次触发创建事件。

## 5. 添加领域事件处理器和 Query

新建 **GetBlog.cs**。定义接口返回的只读快照与查询请求。

```csharp
using System.Collections.Concurrent;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Repositories;

/// <summary>向查询方返回只读快照，避免公开聚合的内部状态。</summary>
internal sealed record BlogDto(Guid Id, string Name, string Code);

/// <summary>根据创建结果读取一篇博客。</summary>
internal sealed record GetBlogQuery(Guid Id) : IQuery<BlogDto>;
```

继续在 **GetBlog.cs** 末尾添加订阅者。它是本例中唯一写入字典的地方。

```csharp
/// <summary>在本地事件处理期间生成读模型，供后续请求查询。</summary>
internal sealed class IndexBlog(ConcurrentDictionary<Guid, BlogDto> index)
    : IDomainEventHandler<BlogCreated>
{
    /// <summary>按标识写入事件携带的快照，重复收到相同事件时覆盖同一条记录。</summary>
    public Task HandleAsync(BlogCreated item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        index[item.Id] = new BlogDto(item.Id, item.Name, item.Code);
        return Task.CompletedTask;
    }
}
```

最后在 **GetBlog.cs** 末尾添加查询处理器。它只读取快照，找不到时交给中间件返回 404。

```csharp
/// <summary>只读取事件生成的快照，不修改博客或产生新事件。</summary>
internal sealed class GetBlogHandler(ConcurrentDictionary<Guid, BlogDto> index)
    : IQueryHandler<GetBlogQuery, BlogDto>
{
    /// <summary>按标识查找博客，找不到时由 Web 中间件将异常转换为 404。</summary>
    public Task<BlogDto> HandleAsync(GetBlogQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(index.TryGetValue(query.Id, out var blog)
            ? blog : throw new EntityNotFoundException());
    }
}
```

## 6. 创建 API 接口

回到 **Program.cs**，在 `app.UseNexDDD();` 后追加两个端点和启动语句。写入调用 `SendAsync`，读取调用 `QueryAsync`，二者都传递请求的取消信号。

```csharp
app.MapPost("/blogs", async (CreateBlogCommand command, ICommandDispatcher dispatcher,
    IResponseStrategy response, CancellationToken ct) =>
    response.Success(await dispatcher.SendAsync(command, ct)));

app.MapGet("/blogs/{id:guid}", async (Guid id, IQueryDispatcher dispatcher,
    IResponseStrategy response, CancellationToken ct) =>
    response.Success(await dispatcher.QueryAsync(new GetBlogQuery(id), ct)));

await app.RunAsync();
```

在 `v2` 目录执行。先确认前面的示例服务已停止，再用同一组 POST 和 GET 命令验证自己写的项目。

```sh
dotnet run --project artifacts/BlogDemo -c Release --no-launch-profile -- --urls http://127.0.0.1:5189
```

## 试一次失败请求

在终端二沿用前面的 `$base` 或 `base`，把博客名称留空。

```powershell
$bad = Invoke-RestMethod "$base/blogs" -Method Post -ContentType 'application/json' -Body '{"name":"","code":"dev-notes"}' -SkipHttpErrorCheck -StatusCodeVariable status
$status
$bad.code
$bad.errors[0].path
```

```bash
curl -sSi "$base/blogs" -H 'Content-Type: application/json' -d '{"name":"","code":"dev-notes"}'
```

| 尝试 | 应看到 | 去哪里找原因 |
|---|---|---|
| 名称留空 | 400，`Input.Invalid`，`errors[0].path` 为 `Name` | 输入验证拒绝请求，尚未进入处理器 |
| 名称填 `demo`，短码改成 `admin` | 422，`Blog.ReservedCode` | 格式正确，聚合拒绝了保留字 |
| GET 请求使用 `00000000-0000-0000-0000-000000000000` | 404，`Resource.Missing` | 路由匹配成功，但查询没有找到快照 |

如果正常的 POST 成功，紧接着 GET 却返回 404，先核对 ID 和进程是否相同，再检查 `events.Track(blog)` 和 `IndexBlog` 是否已登记。在 `v2` 运行 `dotnet test tests/NexDDD.Web.Tests -c Release --filter FullyQualifiedName~BlogQuickstartTests` 可以自动检查[这些场景](../../../v2/tests/NexDDD.Web.Tests/BlogQuickstartTests.cs)。

## 本章完成了什么

```text
POST /blogs → SendAsync → CreateBlogHandler → Blog.Create → BlogCreated → IndexBlog
GET  /blogs/{id} → QueryAsync → GetBlogHandler → BlogDto
```

内存版按 ID 保存快照，重复 POST 会生成新 ID，没有数据库事务、短码唯一约束或重试去重。

## 从旧版博客示例迁移

| [1.x 快速开始](../../02-getting-started.md) | 本篇 2.0 写法 |
|---|---|
| `AddMediatR(...)` 注册处理器 | `AddNexDDD().AddHandlersFrom(...)`，需要输入验证时显式加 `AddValidation()` |
| `IMediator.Send(...)` | 命令用 `SendAsync`，查询用 `QueryAsync`，需要统一入口时注入 `IDispatcher` |
| 处理器实现 `Handle` | 命令、查询、领域事件处理器分别实现 `HandleAsync` |
| `BaseEntity, IAggregateRoot` 和 `AddDomainEvent` | `AggregateRoot<Guid>` 和 `Raise`，应用层先分配 ID |
| 创建命令返回 `bool` | 为了紧接着做 GET，本例选择返回 `Guid`。业务只需确认时也可以返回 `bool` |
| `AddUnitOfWorkBehaviors()` | [进阶篇](blog-persistence.md)通过 `AddEntityFrameworkCore<BlogDb>(...)` 注册工作单元 |

## 下一步

[给同一个博客加上 EF Core、工作单元、幂等与命令锁](blog-persistence.md) · [回到示例目录](../../../v2/README.md)
