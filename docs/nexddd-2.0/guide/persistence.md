# 接入 EF Core，保存业务数据

[返回使用指南](../../../v2/README.md) · [命令与领域事件](inventory.md) · [Web API](web.md)

如果你刚跑完博客快速开始，请直接进入[博客的数据库与事务练习](blog-persistence.md)，继续使用原来的两个端点。

从两个场景选择入口。**Basic.Database** 直接调用仓储，适合先看增删改查和分页。**Trading** 通过命令管线同时保存账户、流水和幂等结果，适合学习事务边界。两者提交数据的位置不同。

## 在隔离库运行

以下命令从仓库根目录执行。需要 .NET SDK 10.0.405、Bash、OpenSSL，以及可通过 `/var/run/docker.sock` 访问的本机 Linux Docker 引擎和 `postgres:17-alpine` 镜像。Windows 用户可以在具备这些工具和本机 Docker 集成的 Linux 环境中执行。只用合成数据和脚本创建的临时资源。

```bash
cd v2
bash eng/with-database.sh postgres dotnet run --project samples/NexDDD.Samples.Basic.Database -c Release
bash eng/with-database.sh postgres dotnet run --project samples/NexDDD.Samples.Trading -c Release
```

[隔离脚本](../../../v2/eng/with-database.sh)为每条命令分别创建空库，生成临时凭据，绑定本机随机端口，结束后回收容器。示例只在空库中建表。直接启动项目会收到使用隔离脚本的提示。已有业务库请先看[存量库迁移与回退](../../development/M7-pilot.md)。

| 项目 | 程序会检查的结果 |
|---|---|
| Basic.Database | 改名后第一项为水表，第二项为电表。筛选命中 2 项，合计 100。删除后找不到第一项 |
| Trading | 初始余额 200，充值后 300，扣费后 220。重复充值返回第一次的回执。流水共 2 笔，净入账 20 |

## 商品例子，何时调用仓储

[Basic.Database/Program.cs](../../../v2/samples/NexDDD.Samples.Basic.Database/Program.cs) 使用 `NexDDD.Provider.EntityFrameworkCore` 和 `Npgsql.EntityFrameworkCore.PostgreSQL`。前者提供仓储和工作单元，后者让 EF 使用 PostgreSQL。下面都是从示例上下文中摘出的片段。

### 注册和映射

在宿主中将脚本提供的连接参数交给驱动。`AddEntityFrameworkCore` 还注册了默认泛型仓储和命令工作单元行为，普通聚合无需再写空仓储类。

```csharp
services.AddNexDDD()
    .AddEntityFrameworkCore<ProductsContext>(o => o.UseNpgsql(connection.ConnectionString));
```

在 `ProductsContext.OnModelCreating` 中先配置实体，再应用框架约定。新对象的标识由应用提供，例如 `new Product(1, "表", 20)`。使用 `Guid` 时可以注入 `IIdGenerator<Guid>`。

```csharp
model.Entity<Product>().Property(p => p.Price).HasPrecision(18, 2);
model.ConfigureNexDDD();
```

### 修改并保存

以下片段假设示例已插入三条商品，`sp` 和 `db` 来自同一作用域。`GetAsync` 在没有可见记录时抛出 `EntityNotFoundException`。允许缺失时用 `FindAsync` 并处理空值。

```csharp
var products = sp.GetRequiredService<IRepository<Product, long>>();
var first = await products.GetAsync(1);
first.Rename("水表");
products.Update(first);
await db.SaveChangesAsync();
```

这里直接在控制台调用仓储，未通过 `SendAsync`，示例自行保存。**在启用工作单元的命令处理器中，登记变更后交给外层提交**。如果后台作业也需要统一处理事务与领域事件，可使用 [Registry.Change](../../../v2/tests/MeterRegistry/Nex/Registry.cs) 的方式，在 `await using` 中 `BeginAsync`，完成后调用 `CompleteAsync`。

| 要做的事 | 使用的接口 | 注意事项 |
|---|---|---|
| 新增、变更、移除聚合 | `IRepository<T, TId>` | `AddAsync`、`Update`、`Remove` 登记变更。修改已有对象后显式调用 `Update` |
| 根据条件查找、统计、投影 | `IReadRepository<T, TId>` | 聚合和普通实体都可以读取。`ListAsync` 可以同时传条件和投影 |
| 分页、汇总、自定义排序 | `ILinqQuery<T>` | 让支持 LINQ 的 Provider 翻译表达式，在作用域内完成查询 |
| 集合更新或删除 | `IBulkRepository<T, TId>` | 集合操作直接执行，不自动触发领域事件。需要逐笔执行业务规则时改走聚合方法 |

### 在一次筛选上分页和求和

```csharp
var matching = sp.GetRequiredService<ILinqQuery<Product>>()
    .Query().WhereIf(true, p => p.Price >= 20);
var rows = matching.OrderBy(p => p.Price).ThenBy(p => p.Id)
    .Select(p => new { p.Id, p.Name });
var page = await rows.ToPageAsync(1, 1);
var next = await rows.ToSliceAsync(2, 1);
var sum = await matching.SumAsync(p => p.Price);
```

分页从 1 开始。价格分别为 20、80、5，第三件被过滤。相同价格再按唯一标识排序，保证翻页顺序确定。需要总数时用 `page.Total`，只想知道能否继续加载时用 `next.HasMore`。合计使用原筛选条件，覆盖所有匹配商品。更多筛选复用见 [PaymentReport](../../../v2/samples/NexDDD.Samples.Trading/Application/PaymentReport.cs)。

## 交易例子，一次命令如何完成提交

[Trading 的注册代码](../../../v2/samples/NexDDD.Samples.Trading/Infrastructure/TradingContext.cs)将 EF、数据库幂等、策略和原回执查询组合在一起。下列代码在 `AddTrading` 内，`configure` 由宿主传入。

```csharp
services.AddScoped<ICompletedResult<PostPayment, Receipt>, ReadReceipt>();
services.AddNexDDD()
    .AddHandler<PostingHandler>()
    .AddHandler<LedgerWriter>()
    .AddValidation()
    .AddEntityFrameworkCore<TradingContext>(configure)
    .AddDatabaseIdempotency()
    .AddIdempotencyPolicy<PostPayment, PaymentPolicy>();
```

还要在模型中调用 `model.ConfigureDatabaseIdempotency()` 映射幂等表。该示例为流水的作用域、渠道、商户和支付号建立联合唯一索引。启用标准行为后，运行次序为验证、幂等、可选命令锁、工作单元。示例没有使用命令锁。启动时调用 `host.ValidateNexDDD()` 可检查标准行为顺序与组件要求。

[交易入口](../../../v2/samples/NexDDD.Samples.Trading/Program.cs)用同一个支付号重发第一笔命令。

```csharp
var commands = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
var recharge = new PostPayment(1, "P", "M", "P1", 100);
var first = await commands.SendAsync(recharge);
var debit = await commands.SendAsync(new PostPayment(1, "P", "M", "D1", 80, true));
var replay = await commands.SendAsync(recharge);
```

1. [PaymentPolicy](../../../v2/samples/NexDDD.Samples.Trading/Application/Posting.cs) 用渠道、商户和支付号标识交易，用账户、币种、金额和方向核对请求参数。同键但金额不同会产生冲突。
2. `PostingHandler` 通过仓储加载账户，调用 [Account.Post](../../../v2/samples/NexDDD.Samples.Trading/Domain/Account.cs) 检查金额和余额，最后调用 `accounts.Update(account)`。
3. `Account` 记录 `Posted` 事件。余额写入当前事务后，`LedgerWriter` 用事件中的当时余额登记流水。外层[工作单元](../../../v2/src/NexDDD.Core/UnitOfWork/UnitOfWorkBehavior.cs)完成保存与提交。嵌套命令共享工作单元，内部失败后即使外层捕获异常也不能继续提交。
4. 重发 `P1` 时，`ReadReceipt` 从原流水读取历史结果。`replay.Balance` 为 **300**，此时账户实际余额为 **220**。调用方要看当前余额，应另发查询。

## 遇到冲突或需要跨服务通知

- **版本冲突**。实现 `IHasVersion` 的对象可在 `Update` 时传入预期版本。遇到 `ConcurrencyConflictException` 先重新读取，再决定是否重算。参考[档案修改示例](../../../v2/tests/MeterRegistry/Nex/Registry.cs)。
- **提交结果未知**。`CommitOutcomeUnknownException` 表示需要核实。保留业务键，核对流水和幂等状态，避免直接换号重发。参见[核实流程](../../development/M9-water.md)。
- **跨服务通知**。本地领域事件仅在当前应用内分发。需要可靠投递时，使用[独立消息示例](../../../v2/samples/NexDDD.Samples.Trading.Messaging/Program.cs)和[消息隔离运行步骤](../../development/messaging.md)。此处 CAP 同事务适配针对 PostgreSQL。消息登记、投递、消费成功是三个不同的结果。

需要把租户、商户权限和操作人也放入数据访问范围时，从[水电表档案完整接入](../../development/M10-start.md)继续。

## 领域事件与嵌套命令

见 [ADR 0016](../docs/adr/0016-domain-event-commands.md)。EF Core 先保存本批变更，事件处理器可通过当前事务查到刚写入的状态。内层命令返回前会保存、处理自己的事件并写入派生记录。所有内层操作沿用同一事务。最外层完成前，业务返回值和数据库写入都可能随外层失败而撤销。显式提前保存也遵循这个顺序。事件处理器不能主动重入保存。

以下调用使用 `NexDDD.DependencyInjection` 和 `NexDDD.DomainEvents`。在宿主组合根配置一次，示例值均为默认值。

```csharp
services.AddNexDDD().ConfigureDomainEventCommands(options =>
{
    options.Detection = EventCommandDetection.Warn;
    options.TraceHandlers = false;
    options.MaxDepth = 8;
    options.MaxCommandsPerRoot = 64;
});
```

- `Warn` 允许调用并通过宿主的 ILogger 输出 NEX_EVENT_COMMAND 和调用路径。未接入日志的宿主不产生可见告警。切换到 `Off` 可关闭可选告警。切换到 `Throw` 会在子命令进入管线前拒绝，捕获异常也无法恢复当前事务的提交资格。
- `TraceHandlers` 为每个订阅者启用 NexDDD 追踪源下的 `domain.event.handler` 活动，记录根命令、事件和处理器类型。它与检测开关相互独立。
- 命令和事件各自最多同时嵌套 `MaxDepth` 层，根层计一，允许 1 到 64。每个根命令或独立事件下的事件命令总数受 `MaxCommandsPerRoot` 限制。关闭告警仍限制递归和扇出。

原先在事件中读取数据库旧值的业务要改用事件携带的原始事实。嵌套命令可能提前写入已有跟踪变更，持锁时间随之增加。不同入口保持一致的资源访问顺序，避免在锁内调用远程服务。普通嵌套命令不独立占用幂等键或命令锁。需要独立提交、可靠重试的动作显式使用事务发件箱和独立消费者。
