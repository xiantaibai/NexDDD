# 把博客保存到数据库

[返回快速开始](02-getting-started.md) · [使用指南](../../../v2/README.md) · [仓储、分页与交易](persistence.md)

继续修改上篇自己创建的 `v2/artifacts/BlogDemo`。保持 `POST /blogs` 和 `GET /blogs/{id}` 两条路由，以及 `Blog.cs` 的领域规则。先接通数据库，跑通后再按需增加幂等或锁。

| 步骤 | 要解决的问题 | 所需环境 |
|---|---|---|
| 1–4，EF Core 与工作单元 | 让写入和读取使用同一个数据库 | 编译只需 .NET 10 和 NuGet。运行需隔离的 PostgreSQL |
| 5，命令幂等 | 同一笔创建请求重试时避免重复执行 | 复用 PostgreSQL |
| 6，命令锁 | 两个不同请求争用同一短码时限制并发 | 额外启动隔离的 Redis |

下文命令均在 `v2` 目录执行。运行部分使用 Linux、Bash、OpenSSL 和本机 Docker 的 `/var/run/docker.sock`，需要 `postgres:17-alpine` 镜像。仅在本机演示，不连接现有数据库。不具备这些条件时可以先执行到编译，继续使用[内存示例](02-getting-started.md)练习 HTTP。

## 1. 添加 EF Core 引用并创建 DbContext

在 **BlogDemo.csproj** 引用 `NexDDD.Web` 的同一个 `ItemGroup` 中追加两行。版本由上级目录的 [Directory.Packages.props](../../../v2/Directory.Packages.props) 提供。

```xml
<ProjectReference Include="../../src/Providers/NexDDD.Provider.EntityFrameworkCore/NexDDD.Provider.EntityFrameworkCore.csproj" />
<PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" />
```

新建 **BlogDb.cs**。唯一索引负责保护短码，应用仍在创建聚合前生成 GUID。`ConfigureNexDDD()` 放在业务映射之后，负责标识、事件集合及并发字段等约定。

```csharp
using Microsoft.EntityFrameworkCore;
using NexDDD.Provider.EntityFrameworkCore;

/// <summary>在同一上下文中保存博客，并约束短码唯一。</summary>
internal sealed class BlogDb(DbContextOptions<BlogDb> options) : DbContext(options)
{
    /// <summary>先登记业务实体和唯一索引，再应用框架映射。</summary>
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Blog>().HasIndex(x => x.Code).IsUnique();
        model.ConfigureNexDDD();
    }
}
```

## 2. 在 Program.cs 注册工作单元

保留原来的 `using` 和 `var builder = WebApplication.CreateBuilder(args);`。移除 `using System.Collections.Concurrent;`，在文件顶部补上以下引用。

```csharp
using Microsoft.EntityFrameworkCore;
using NexDDD.Provider.EntityFrameworkCore;
using Npgsql;
```

把 `var builder` 之后、`var app = builder.Build();` 之前的内容**全部替换**为下面的代码。临时端口和密码由[隔离脚本](../../../v2/eng/with-database.sh)传入。不要打印连接串。

```csharp
if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("请通过 with-database.sh postgres 启动。");

var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Username = "postgres",
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD"),
    Database = "nexddd_test"
};
var nex = builder.Services.AddNexDDD()
    .AddWeb()
    .AddValidation()
    .AddHandlersFrom(typeof(CreateBlogHandler).Assembly)
    .AddEntityFrameworkCore<BlogDb>(o => o.UseNpgsql(connection.ConnectionString));
```

在 `app.Services.ValidateNexDDD();` 后、`app.UseNexDDD();` 前加入一次建表步骤。只对本教程的空白临时库使用 `EnsureCreatedAsync`。已有库应使用经过审核的迁移。

```csharp
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<BlogDb>();
    await db.Database.EnsureCreatedAsync();
}
```

`AddEntityFrameworkCore<BlogDb>` 同时登记上下文、默认仓储和命令工作单元。无需再调用 1.x 的 `AddUnitOfWorkBehaviors()`。两条 API 路由不变。

## 3. 改用泛型仓储

**CreateBlog.cs** 中将 `using NexDDD.DomainEvents;` 换成 `using NexDDD.Repositories;` 和 `using NexDDD.Domain;` 两行，保留命令定义，替换整个 `CreateBlogHandler`。

```csharp
/// <summary>新增博客聚合，交给最外层命令统一保存。</summary>
internal sealed class CreateBlogHandler(IIdGenerator<Guid> ids, IRepository<Blog, Guid> blogs)
    : ICommandHandler<CreateBlogCommand, Guid>
{
    /// <summary>先检查短码占用，再登记新聚合；并发写入最终由数据库唯一索引保护。</summary>
    public async Task<Guid> HandleAsync(CreateBlogCommand command, CancellationToken ct)
    {
        var blog = Blog.Create(await ids.NextAsync(ct), command.Name, command.Code);
        if (await blogs.AnyAsync(x => x.Code == blog.Code, ct))
            throw new DomainException(new ErrorDefinition("Blog.CodeTaken", "该短码已被使用。"));
        await blogs.AddAsync(blog, ct);
        return blog.Id;
    }
}
```

处理器不用调用 `SaveChangesAsync` 或 `events.Track`。工作单元会发现 EF 正在跟踪的聚合，先将变更写入当前事务，再分发事件。

**GetBlog.cs** 中删除 `using System.Collections.Concurrent;`，保留 `BlogDto`、`GetBlogQuery` 和其他引用。用下面两种类型替换原来的 `IndexBlog` 和 `GetBlogHandler`。订阅者只记录收到事件这一事实，查询从数据库读取。

```csharp
/// <summary>记录写入后、提交前收到的本地事件，日志不能作为已提交凭证。</summary>
internal sealed class ObserveBlog(ILogger<ObserveBlog> logger) : IDomainEventHandler<BlogCreated>
{
    /// <summary>直接使用事件携带的标识，此时数据库里可能还查不到新博客。</summary>
    public Task HandleAsync(BlogCreated item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        logger.LogInformation("收到待保存博客的创建事件，标识为 {BlogId}", item.Id);
        return Task.CompletedTask;
    }
}

/// <summary>从只读仓储获取博客并返回对外快照。</summary>
internal sealed class GetBlogHandler(IReadRepository<Blog, Guid> blogs)
    : IQueryHandler<GetBlogQuery, BlogDto>
{
    /// <summary>按标识读取博客，找不到时由 Web 中间件转换为 404。</summary>
    public async Task<BlogDto> HandleAsync(GetBlogQuery query, CancellationToken ct)
    {
        var blog = await blogs.GetAsync(query.Id, ct);
        return new BlogDto(blog.Id, blog.Name, blog.Code);
    }
}
```

## 4. 验证保存与查询

```bash
dotnet build artifacts/BlogDemo -c Release
bash eng/with-database.sh postgres dotnet run --project artifacts/BlogDemo -c Release --no-build --no-launch-profile -- --urls http://127.0.0.1:5189
```

在第二个终端重复[上篇的 POST 和 GET](02-getting-started.md)。第一次创建应得到 GUID，按 ID 查询应读回“开发笔记”。再**顺序**提交相同短码，预期返回 422 和 `Blog.CodeTaken`。并发时两个请求可能都通过预查，唯一索引仍能阻止重复写入；本例没有把并发唯一约束异常转换为 422。

服务端会先记录 `BlogCreated`，再保存并提交。内层命令与外层共享事务，内层失败后外层即使捕获异常也不能强行提交。外部消息需要[可靠投递](../../development/messaging.md)。按 Ctrl+C 结束脚本时会回收容器，再次启动会得到新的空库。

## 5. 可选，启用命令幂等

假设客户端已经发出创建请求，但未收到响应。让它为每次**独立创建**生成一个 `requestId`，重试时沿用同一个值。两个不同请求可以竞争同一个短码，所以请求号与短码承担不同职责。

1. 在 **CreateBlog.cs** 的 `CreateBlogCommand(` 后插入第一个参数 `[property: Required, MaxLength(64)] string RequestId,`，原来的名称与短码参数保持不变。
2. 在 **BlogDb.cs** 的 `model.ConfigureNexDDD();` 后添加 `model.ConfigureDatabaseIdempotency();`，将占位表映射到同一数据库。
3. 新建 **BlogPolicy.cs**，对影响创建结果的参数计算指纹。

```csharp
using NexDDD.Idempotency;

/// <summary>在当前操作范围内用请求号识别重试，用参数指纹识别冲突。</summary>
internal sealed class BlogPolicy : IIdempotencyPolicy<CreateBlogCommand>
{
    /// <summary>同一请求号必须始终对应相同的名称和短码。</summary>
    public IdempotencyRule Describe(CreateBlogCommand command) =>
        new("blog.create", command.RequestId,
            IdempotencyRule.Digest(command.Name.Trim(), command.Code));
}
```

在 **Program.cs** 顶部添加 `using NexDDD.Idempotency;`，在 `var app = builder.Build();` 前加入以下注册。重新执行第 4 步的编译和启动命令，让隔离脚本创建包含幂等表的新库。

```csharp
nex.AddDatabaseIdempotency()
    .AddIdempotencyPolicy<CreateBlogCommand, BlogPolicy>();
```

在第二个终端执行两次相同请求。

```bash
for attempt in 1 2; do
  curl -sSi http://127.0.0.1:5189/blogs -H 'Content-Type: application/json' \
    -d '{"requestId":"try-001","name":"Notes","code":"dev-notes"}'
done
```

| 条件 | 预期结果 |
|---|---|
| 首次成功 | 200 和博客 ID，完成标记与博客写入在同一事务内提交 |
| 保留期内同号同参数，前一次已完成 | 409，`Idempotency.Completed`，不会再次进入创建处理器 |
| 同号改名后再试，指纹不一致 | 409，`Idempotency.Conflict` |
| 收到 `Commit.Unknown` 或 `Idempotency.Uncertain` | 503，先按业务事实核实结果，避免换号盲目重试 |

本例没有注册回执读取器。如需重复请求返回原 ID，需持久保存请求号到结果的映射，并实现 `ICompletedResult<CreateBlogCommand, Guid>`，参考[交易回执](persistence.md)。幂等保留期有限，不能去掉短码唯一索引。

## 6. 可选，启用命令锁

只需防止短码重复时，唯一索引已经能保护数据。如果多个节点需要在创建前互斥处理同一短码，可继续加锁。下面承接第 5 步，需要额外的 `redis:7-alpine` 镜像。

在 **BlogDemo.csproj** 的 `ItemGroup` 添加引用。

```xml
<ProjectReference Include="../../src/Providers/NexDDD.Provider.Redis/NexDDD.Provider.Redis.csproj" />
```

在 **BlogPolicy.cs** 顶部加 `using NexDDD.Locking;`，在文件末尾追加策略。

```csharp
/// <summary>以博客短码区分共享资源，不同请求号也需要争用同一资源。</summary>
internal sealed class BlogCodeLock : ICommandLockPolicy<CreateBlogCommand>
{
    /// <summary>为当前短码申请十秒租约，失锁时须停止处理。</summary>
    public LockRule Describe(CreateBlogCommand command) =>
        new("blog.code", command.Code, TimeSpan.FromSeconds(10));
}
```

在 **Program.cs** 顶部添加 `using NexDDD.Locking;`、`using NexDDD.Provider.Redis;` 和 `using StackExchange.Redis;`。在幂等注册后、`builder.Build()` 前添加以下代码。端口和密码来自[临时 Redis 脚本](../../../v2/eng/with-redis.sh)。

```csharp
var redisPort = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_REDIS_PORT")!);
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(new ConfigurationOptions
    {
        EndPoints = { { "127.0.0.1", redisPort } },
        Password = Environment.GetEnvironmentVariable("NEXDDD_REDIS_PASSWORD")
    }));
nex.AddRedisLock().AddCommandLock<CreateBlogCommand, BlogCodeLock>();
```

同时启动两种隔离服务，再用第 5 步的请求验证。锁竞争要用**不同请求号、相同短码**并发尝试。只有执行时间重叠且未取得租约时，才会收到 409 和 `Lock.Busy`。先后执行可能得到 `Blog.CodeTaken`。

```bash
dotnet build artifacts/BlogDemo -c Release
bash eng/with-redis.sh bash eng/with-database.sh postgres dotnet run --project artifacts/BlogDemo -c Release --no-build --no-launch-profile -- --urls http://127.0.0.1:5189
```

## 推荐的管线顺序

框架先检查已声明的权限和资源策略。本例为了在本机练习，未配置登录或业务权限。启用上述全部能力后，一次新的创建请求按以下顺序执行。

```text
输入验证 → 幂等检查 → 命令锁 → 工作单元 → CreateBlogHandler
    → 分发 BlogCreated → 在事务内标记幂等完成 → 保存业务变更 → 提交事务
```

框架会把后注册的标准保护行为放到工作单元之前。幂等标记和业务写入一起提交或回滚。嵌套命令不独立申请幂等资格或重复加锁。

[工作单元实现](../../../v2/src/Providers/NexDDD.Provider.EntityFrameworkCore/EfUnitOfWork.cs) · [命令保护顺序](../../../v2/src/NexDDD.Core/DependencyInjection/DispatchExtensions.cs) · [Redis 锁与失锁处理](../../development/redis.md)
