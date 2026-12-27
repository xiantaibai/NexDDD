# 从空项目到第一次水表领用

[返回使用指南](../../../v2/README.md) · [下一步，接入 Web API](web.md)

仓库有 10 只水表。工作人员领用 3 只后，应剩余 7 只，台账累计领用 3 只。这个用例只管理一种水表，用一份内存库存演示读写分工。先运行，再沿着调试器看一次请求。

## 1. 选择运行方式

**已有仓库，直接运行**。从仓库根目录执行。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Inventory -c Release
```

**想把业务代码放进自己的项目**，可以在新的 PowerShell 7 终端从仓库根目录执行下方脚本。它在系统临时目录新建 `net10.0` 项目，引用本地 Core 和微软 DI，复制 `Domain`、`Application` 和 `Program.cs`，最后打印新项目目录。源码引用需要保留当前仓库。这里的 `&&` 会在上一步出错时停止后续操作。

```powershell
$v2 = (Resolve-Path ./v2 -ErrorAction Stop).Path
$sample = Join-Path $v2 'samples/NexDDD.Samples.Inventory'
$app = Join-Path ([IO.Path]::GetTempPath()) ("MeterDemo-" + [guid]::NewGuid())
$project = Join-Path $app 'MeterDemo.csproj'
dotnet new console -n MeterDemo -o $app --framework net10.0 --no-restore &&
    dotnet add $project reference "$v2/src/NexDDD.Core/NexDDD.Core.csproj" &&
    dotnet add $project package Microsoft.Extensions.DependencyInjection --version 10.0.0 --no-restore &&
    Copy-Item -LiteralPath "$sample/Domain","$sample/Application","$sample/Program.cs" -Destination $app -Recurse -ErrorAction Stop &&
    dotnet run --project $project -c Release
$app
```

两条路径都会得到[相同输出](../../../v2/README.md)。新项目使用自带的目标框架和显式包版本，不需要复制仓库的构建配置。[示例项目文件](../../../v2/samples/NexDDD.Samples.Inventory/NexDDD.Samples.Inventory.csproj)省略了由 `v2` 目录统一提供的配置，不能单独拷走使用。

## 2. 看清读写边界

| 文件 | 要解决的问题 | 输入和结果 |
|---|---|---|
| [Domain/Stock.cs](../../../v2/samples/NexDDD.Samples.Inventory/Domain/Stock.cs) | 当前库存允许领用吗？ | `Stock.Issue` 校验后扣减，记录 `StockIssued` |
| [Application/Issuing.cs](../../../v2/samples/NexDDD.Samples.Inventory/Application/Issuing.cs) | 谁执行领用，谁登记台账？ | `IssueHandler` 接收 `IssueStock`，返回余量。`RecordIssue` 消费本地事件 |
| [Application/GetStock.cs](../../../v2/samples/NexDDD.Samples.Inventory/Application/GetStock.cs) | 调用方需要看到哪些数据？ | `GetStockHandler` 返回只读快照 `StockSummary(Available, Issued)` |
| [Program.cs](../../../v2/samples/NexDDD.Samples.Inventory/Program.cs) | 谁提供依赖、发请求、处理失败？ | 宿主创建作用域，发出命令和查询，检查结果 |

命令返回一个 `int`，让调用方立即知道剩余数量。查询返回一个快照，其中 `Available` 来自聚合，`Issued` 来自事件台账。两份数据独立核对，忘记登记事件时就能发现问题。这个例子在一个进程内实现 CQRS，不要求分库。

## 3. 在宿主中注册

下面是 `Program.cs` 的注册部分。`AddNexDDD` 来自 `NexDDD.DependencyInjection`，`AddValidation` 来自 `NexDDD.Validation`，分发器契约在 `NexDDD.Dispatching` 中。

```csharp
var services = new ServiceCollection();
services.AddScoped(_ => new Stock(id: 1, available: 10));
services.AddScoped<List<StockIssued>>();
services.AddNexDDD()
    .AddValidation()
    .AddHandler<IssueHandler>()
    .AddHandler<RecordIssue>()
    .AddHandler<GetStockHandler>();
```

- `AddScoped` 使库存和台账在本次演示内共享。这里只按顺序调用，内存集合不用于并发写入。实际 Web 请求各有自己的作用域。
- `AddValidation` 运行输入注解和附加验证器。命令上用 `[property: Range(1, int.MaxValue)]` 标注位置参数生成的属性。
- `AddHandler<T>` 显式登记实现。业务增长后可以将三个 `AddHandler` 调用**整体替换**为 `.AddHandlersFrom(typeof(IssueHandler).Assembly)`。只传处理器所在的程序集，避免重复登记。命令和查询各自只能有一个对应处理器，同一领域事件允许多个不同订阅者。

控制台负责创建和释放容器及作用域。`ValidateOnBuild` 检查服务依赖，`ValidateScopes` 有助于发现生命周期用错的问题。`ValidateNexDDD()` 额外检查标准管线顺序和已声明的组件要求。

```csharp
await using var host = services.BuildServiceProvider(new ServiceProviderOptions
{
    ValidateScopes = true,
    ValidateOnBuild = true
});
host.ValidateNexDDD();
await using var scope = host.CreateAsyncScope();
var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
```

ASP.NET Core 已提供容器和请求作用域，可直接注入分发器。不要在每个端点重复构建容器。

## 4. 写命令并跟踪一次成功领用

命令只描述本次想领多少只。`ICommand<int>` 中的 `int` 约定了成功返回的余量类型。以下是 [Issuing.cs](../../../v2/samples/NexDDD.Samples.Inventory/Application/Issuing.cs) 中的命令定义。

```csharp
/// <summary>申请从当前库存领用水表，成功时返回剩余数量。</summary>
/// <param name="Quantity">本次领用数量，单位为只，输入验证会拦截非正数。</param>
internal sealed record IssueStock([property: Range(1, int.MaxValue)] int Quantity) : ICommand<int>;
```

`IssueHandler` 实现 `ICommandHandler<IssueStock, int>`。它从构造函数取得库存和事件队列，在 `HandleAsync` 中依次做四件事。

```csharp
ct.ThrowIfCancellationRequested();
stock.Issue(command.Quantity);
events.Track(stock);
return Task.FromResult(stock.Available);
```

查询处理器 `GetStockHandler` 实现 `IQueryHandler<GetStock, StockSummary>`。它从台账中汇总已领用量，仅返回调用方所需的两个数字。

```csharp
var issued = journal.Where(item => item.StockId == stock.Id).Sum(item => item.Quantity);
return Task.FromResult(new StockSummary(stock.Available, issued));
```

在 `Program.cs` 的 `SendAsync` 处打断点，然后依次进入下表中的方法。

```csharp
var initial = await dispatcher.QueryAsync(new GetStock());
var remaining = await dispatcher.SendAsync(new IssueStock(3));
var current = await dispatcher.QueryAsync(new GetStock());
```

| 断点 | 能观察到什么 |
|---|---|
| `GetStockHandler.HandleAsync` 首次调用 | 查询得到可用 10、累计 0。查询没有改变库存 |
| `IssueHandler.HandleAsync` | 输入已经通过验证，`command.Quantity` 为 3 |
| `Stock.Issue` | 先检查余量，再扣到 7。`Raise(new StockIssued(Id, quantity))` 把事实暂存在聚合上 |
| `events.Track(stock)` | 将该聚合登记为事件来源，队列知道该去哪里取事件 |
| `RecordIssue.HandleAsync` | 最外层命令返回前，分发器从队列取出事件，订阅者登记 3 只 |
| `GetStockHandler.HandleAsync` 再次调用 | 此时 `remaining` 为 7，快照的 `Available` 为 7、`Issued` 为 3 |

`Raise`、跟踪事件来源、执行订阅者发生在不同时间。这里没有数据库工作单元，[分发器](../../../v2/src/NexDDD.Core/Dispatching/Dispatcher.cs)在最外层命令处理完后排空[本地队列](../../../v2/src/NexDDD.Core/DomainEvents/DomainEventQueue.cs)。接入 EF 后，工作单元先写入当前事务再分发跟踪实体的事件，见[事务示例](persistence.md)。

## 5. 区分输入错误和业务拒绝

| 试验 | 停在哪里 | 调用方读取什么 |
|---|---|---|
| `new IssueStock(0)` | 输入管线拦截，未进入 `IssueHandler` | `InputValidationException.Errors[0].Path` 为 `Quantity` |
| `new IssueStock(8)` | 数量为正，但 `Stock.Issue` 发现只剩 7 只 | `DomainException.Error.Code` 为 `Stock.Insufficient` |
| 再发 `new GetStock()` | 读取库存和台账 | 仍为可用 7、累计 3 |

为什么聚合还要检查正数？导入或其他业务代码也可能直接调用领域方法。绕过输入管线传入非正数时，聚合会拒绝并给出 `Stock.InvalidQuantity`。调用方按稳定的错误码分支，提示文本可以按需翻译。

这两次失败都发生在修改之前。**内存示例不提供回滚**。如果扣减后订阅者失败或操作被取消，内存对象可能已经改变。需要可靠地同时保存库存和台账时，使用同一个数据库工作单元。

## 6. 自己试一次边界值

在刚才生成的临时项目中，把下面几行追加到 `Program.cs` 末尾，再运行 `dotnet run --project $project -c Release`。原有检查结束时还剩 7 只，这次恰好全部领完。

```csharp
await dispatcher.SendAsync(new IssueStock(7));
var empty = await dispatcher.QueryAsync(new GetStock());
Console.WriteLine($"可用 {empty.Available}，累计领用 {empty.Issued}。");
```

预期最后一行是 `可用 0，累计领用 10。`。如果把 7 换成 8，会在 `Stock.Issue` 收到库存不足的领域异常。把断点放在 `RecordIssue`，可以对比哪一次调用会登记台账。
