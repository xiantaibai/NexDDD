# NexDDD 2.0 使用指南

## 快速开始

第一次使用可选一条路线。两条都直接运行仓库源码，无需配置数据库。

1. **[创建博客 Web API](../docs/nexddd-2.0/guide/02-getting-started.md)**。先运行 POST 和 GET，再从空项目逐步注册框架、定义命令、创建聚合根、处理事件和编写查询。适合从 1.x 的博客教程转过来的读者。
2. **[控制台领用水表](../docs/nexddd-2.0/guide/inventory.md)**。只开一个终端，查看成功写入、输入错误、业务拒绝和查询结果。可以直接运行下面的命令。

需要持久化时，接着阅读[博客进阶](../docs/nexddd-2.0/guide/blog-persistence.md)。沿用相同的命令和路由，逐步增加 EF Core、工作单元、幂等和命令锁。

## 运行控制台例子

从仓库根目录进入 `v2`，让 .NET CLI 读取本目录的 [global.json](global.json)。使用 .NET SDK 10.0.405 或同一功能带的更新补丁。首次还原需要能访问 [NuGet 源](NuGet.config)。PowerShell 和 Bash 都可以执行以下命令。

```sh
cd v2
dotnet --version
dotnet run --project samples/NexDDD.Samples.Inventory -c Release
```

```text
期初 10 只，领用 3 只，剩余 7 只。
领用 0 只，输入错误字段为 Quantity。
领用 8 只，业务错误码为 Stock.Insufficient。
再次查询，剩余 7 只，累计领用 3 只。
```

只需这一个控制台进程。重新运行会重置数据。用 IDE 开发时打开 [NexDDD.slnx](NexDDD.slnx)，选择 `NexDDD.Samples.Inventory` 为启动项目。仓库根目录的解决方案用于 1.x。

## 按任务找例子

| 想做什么 | 跟着做 | 可运行源码 | 需要准备 |
|---|---|---|---|
| 从空 Web 项目写第一个博客接口 | [快速开始](../docs/nexddd-2.0/guide/02-getting-started.md) | [Blog.Api](samples/NexDDD.Samples.Blog.Api/Program.cs) | .NET 10，两个终端 |
| 从空项目注册 Core，写第一个业务用例 | [水表领用教程](../docs/nexddd-2.0/guide/inventory.md) | [Inventory](samples/NexDDD.Samples.Inventory/Program.cs) | .NET 10 |
| 创建商品、生成 Guid、处理后续事件、验证数组元素 | [商品命令和事件](samples/NexDDD.Samples.Basic/Products/Handlers.cs) | [Basic](samples/NexDDD.Samples.Basic/Program.cs) | .NET 10 |
| 为命令和查询提供 HTTP 接口，检查 400 和 404 | [Web API 实操](../docs/nexddd-2.0/guide/web.md) | [Basic.Api](samples/NexDDD.Samples.Basic.Api/Program.cs) | .NET 10，两个终端 |
| 新增、修改、分页、统计、删除 | [仓储与查询](../docs/nexddd-2.0/guide/persistence.md) | [Basic.Database](samples/NexDDD.Samples.Basic.Database/Program.cs) | 本机隔离 PostgreSQL |
| 充值、扣费、核对重复请求的回执 | [交易与幂等](../docs/nexddd-2.0/guide/persistence.md) | [Trading](samples/NexDDD.Samples.Trading/Program.cs) | 本机隔离 PostgreSQL |
| 发送到账消息，分别登记指令和报表 | [可靠消息与消费](../docs/development/messaging.md) | [Trading.Messaging](samples/NexDDD.Samples.Trading.Messaging/Program.cs) | PostgreSQL、RabbitMQ，分组消费另需 Redis |
| 使用 `long` 标识，区分订单和明细节点 | [Snowflake 配置](src/Providers/NexDDD.Provider.Snowflake/README.md) | [MeterIds](samples/NexDDD.Samples.MeterIds/Program.cs) | .NET 10，可写临时目录 |

从 `v2` 目录也可以单独运行另两个不需要数据库的示例。

```sh
dotnet run --project samples/NexDDD.Samples.Basic -c Release
dotnet run --project samples/NexDDD.Samples.MeterIds -c Release
```

Basic 会输出创建的商品标识、查询结果“水表”和两个错误字段 `Name, Items[1].Amount`。MeterIds 会输出两个不同的长整型标识。两次运行生成的标识会变化。

## 在自己的应用里用哪些接口

2.0 保留命令和查询分离（CQRS），由 Core 自带的分发器处理。应用可以共用一个数据库。下面几行取自 [Inventory 入口](samples/NexDDD.Samples.Inventory/Program.cs)，在已注册处理器的同一作用域内调用。

```csharp
var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
var remaining = await dispatcher.SendAsync(new IssueStock(3));
var current = await dispatcher.QueryAsync(new GetStock());
```

| 应用中的职责 | 2.0 写法 | 放在哪里 |
|---|---|---|
| 修改状态 | `ICommand<TResult>`、`ICommandHandler<TCommand, TResult>.HandleAsync` | 应用层加载聚合、调用领域方法，并登记变更 |
| 只需完成信号 | `ICommand`、`ICommandHandler<TCommand>` | 调用方直接 `await SendAsync(...)` |
| 读取结果 | `IQuery<TResult>`、`IQueryHandler<TQuery, TResult>.HandleAsync` | 查询处理器投影为 DTO，避免对外暴露可修改的实体 |
| 保护业务规则 | `AggregateRoot<TId>`、`DomainException`、`Raise(...)` | 领域对象判断当前状态是否允许变更 |
| 响应本地变化 | `IDomainEvent`、`IDomainEventHandler<TEvent>` | 在同一业务操作内更新相关数据 |
| 复用处理步骤 | `AddBehavior`、`AddCommandBehavior`、`AddQueryBehavior` | 在宿主按需注册通用、只写或只读的管线行为 |

从 1.x 迁移时，把 `AddMediatR` 的扫描配置改为 `AddNexDDD()` 后显式登记处理器，或用 `AddHandlersFrom` 限定程序集。原来的 `IMediator.Send` 按意图分成 `SendAsync` 和 `QueryAsync`。只处理写请求的端点可以单独注入 `ICommandDispatcher`，读端点注入 `IQueryDispatcher`。完整签名见 [Dispatching/Contracts.cs](src/NexDDD.Core/Dispatching/Contracts.cs)。

## 选择引用方式

- **在本仓库学习或开发**。直接引用 [NexDDD.Core.csproj](src/NexDDD.Core/NexDDD.Core.csproj)。控制台自行提供微软 DI 容器，见 [Inventory 的项目文件](samples/NexDDD.Samples.Inventory/NexDDD.Samples.Inventory.csproj)。目录中的目标框架与依赖版本由 [构建配置](Directory.Build.props) 和 [集中包版本](Directory.Packages.props) 提供。
- **独立应用使用内部预览包**。按[离线包接入步骤](../docs/development/M10-start.md)准备已核验的包源，选择内存或数据库模板。当前 `2.0.0-alpha.2` 供内部试用，未公开发布。不要同时引用同一组件的源码和预览包。
- **按需添加组件**。HTTP 使用 `NexDDD.Web`，数据库使用 `NexDDD.Provider.EntityFrameworkCore` 和对应驱动。其他能力可查阅[租户和数据访问](../docs/development/tenancy.md)、[权限、审计与缓存](../docs/development/web.md)、[Redis 锁与幂等](../docs/development/redis.md)、[诊断](../docs/development/performance.md)和[自定义 Provider](../docs/development/provider-development-guide.md)。

## 常见问题

| 现象 | 先查什么 |
|---|---|
| 本机装了 .NET 10，却提示找不到 SDK | 在 `v2` 下运行 `dotnet --list-sdks` 和 `dotnet --version`，确认满足 `global.json`。例如 10.0.302 不满足 10.0.405 的补丁策略。 |
| 还原报 `NU1301` 或 `NU1900` | 检查包源与网络访问，特别是 NuGet 服务索引和漏洞数据是否可用。源码示例不依赖内部 NexDDD 包源。 |
| 分发时报缺少服务或注册时提示重复处理器 | 检查登记的是处理器实现所在的程序集。同一命令或查询只登记一个处理器，显式注册与扫描二选一。 |
| 查询结果被重置 | Inventory 的数据随作用域释放，Basic.Api 的商品随进程结束清空。跨进程保存请接入数据库。 |

继续阅读 [Core 源码导读](src/NexDDD.Core/README.md) 或 [架构决策](../docs/nexddd-2.0/README.md)。维护框架时，在仓库根目录运行 `bash v2/eng/verify.sh`，它还需要 Bash 与 Python 3。外部服务的测试另行运行。
