# NexDDD 2.0 核心 API 设计

2026-12-15 · 接口评审稿 · 以 Q1–Q133 行为约定为准

这里用 C# 片段检验调用成本与失败边界。类型名、泛型顺序、方法名和重载是实现建议，省略命名空间、部分辅助类型和配置。示例尚未在 2.0 程序集中编译。首个实现迭代应把这些调用路径写成可编译的消费端测试。

## 1. 两种启动方式

最小控制台只需 Core，示例内存存储由应用自己注册。构造容器后在作用域中解析分发器。

```csharp
services.AddNexDDD()
    .AddHandlersFrom(typeof(CreateProduct).Assembly)
    .AddValidation();

var id = await dispatcher.SendAsync(new CreateProduct("水表"), ct);
var product = await dispatcher.QueryAsync(new GetProduct(id), ct);
```

Trading 的注册示意。`configureDb` 等由宿主提供。每个 Add 扩展来自对应包，调用方可以省略未使用的可选组件。

```csharp
services.AddNexDDD()
    .AddHandlersFrom(typeof(Recharge).Assembly)
    .AddValidation()
    .AddMultiTenancy(configureTenants)
    .AddAuthorizationChecks<TradingPermissionChecker>()
    .AddEntityFrameworkCore<TradingDbContext>(configureDb)
    .AddDatabaseIdempotency()
    .AddIdempotencyPolicy<Recharge, RechargeIdempotencyPolicy>()
    .AddAuditing(configureAudit)
    .AddCap(configureCap)
    .AddCapEntityFrameworkCore<TradingDbContext>();
```

声明要使用可靠消息时才增加最后两行及相应业务处理器。M2 Trading 仅运行本地流程，M3 增加主体与审计，M4 通过本地事件处理器显式登记消息。使用 long 主键自动生成时另选生成器。

| 扩展点 | 行为约束 |
|---|---|
| `INexDddBuilder.Services` | 返回当前容器服务集合。扩展包通过公开注册方法登记能力与名称，注册期不构造临时容器 |
| `AddHandlersFrom` / `AddHandler<THandler>` | 只扫描指定程序集或显式类型。命令和查询各自唯一，领域事件允许多个处理器 |
| `AddBehavior` / `AddCommandBehavior` / `AddQueryBehavior` | 按实际注册顺序组装，第一项最外层。通用行为与专用行为合并时保留原顺序 |
| `AddProvider<TContract,TImplementation>` | 无名称表示默认。命名实现独立解析，显式名称缺失不回退。生命周期由注册声明 |
| `ValidateNexDDD()` | 宿主构建完成后、处理首个请求前校验。检查重复默认、重名、处理器冲突、缺失能力及不兼容组合。动态连接和事务仍在运行时检查 |

自定义扩展的示意如下。新包使用框架已发布的公共接口，不要求修改 Core。

```csharp
public interface IIdGenerator<TId>
{
    ValueTask<TId> NextAsync(CancellationToken ct = default);
}

public static class CompanyIdExtensions
{
    public static INexDddBuilder AddCompanyIds(this INexDddBuilder builder)
        => builder.AddProvider<IIdGenerator<long>, CompanyIds>(
            lifetime: ServiceLifetime.Singleton);
}
```

示例单例要求实现本身线程安全。Guid 可用 Core 的默认实现。业务在创建聚合前获取 ID，仓储不能在保存时隐式补发。

## 2. 领域建模

```csharp
public interface IEntity<TId> { TId Id { get; } }
public interface IAggregateRoot<TId> : IEntity<TId> { }
public interface IDomainEvent { }
public interface IHasVersion { long Version { get; } }
public interface IDomainEventSource
{
    IReadOnlyCollection<IDomainEvent> PendingEvents { get; }
    IReadOnlyList<IDomainEvent> TakeEvents();
}

public sealed record AccountCredited(
    Guid AccountId, string Channel, string Merchant,
    string PaymentNo, decimal Amount, DateTimeOffset OccurredAt
) : IDomainEvent;

public sealed class Account : AggregateRoot<Guid>, IHasVersion
{
    public decimal Balance { get; private set; }
    public long Version { get; private set; }
    public Account(Guid id) : base(id) { }

    public void Credit(string channel, string merchant, string paymentNo,
                       decimal amount, DateTimeOffset now)
    {
        if (amount <= 0) throw new DomainException(Errors.InvalidAmount);
        Balance = checked(Balance + amount);
        Raise(new AccountCredited(Id, channel, merchant, paymentNo, amount, now));
    }
}
```

示例限定人民币且由应用检查精度，正式多币种模型须校验币种与账户一致。扣费方法另验余额，不允许负余额。金额在数据库中显式配置精度。`AggregateRoot<TId>` 默认带事件来源，独立实现聚合接口时按需实现事件来源。普通实体只读仓储可用。`Entity` 与 `AggregateRoot` 是 long 的便利基类。值对象继续按 `GetEqualityComponents()` 比较。

创建审计、修改审计、软删除、租户和并发分别按能力声明。租户实现需能区分未赋值与合法值。版本由持久层用映射后的私有 setter 或字段推进。领域对象不读取静态时钟、租户或 DI 容器。

## 3. 命令、查询和事件

```csharp
public interface ICommand<TResult> { }
public interface IQuery<TResult> { }
public interface ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken ct);
}
public interface IQueryHandler<TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    Task<TResult> HandleAsync(TQuery query, CancellationToken ct);
}
public interface ICommandDispatcher
{
    Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default);
}
public interface IQueryDispatcher
{
    Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default);
}
public interface IDomainEventDispatcher
{
    Task DispatchAsync(IDomainEvent item, CancellationToken ct = default);
}
public interface IDispatcher :
    ICommandDispatcher, IQueryDispatcher, IDomainEventDispatcher { }

public interface IBehavior<TRequest, TResult>
{
    Task<TResult> InvokeAsync(TRequest request,
        Func<CancellationToken, Task<TResult>> next, CancellationToken ct);
}
```

无返回命令另提供 `ICommand`、非泛型 Task 及对应处理器。业务结果直接返回。管线可以因验证、授权或有效幂等命中提前结束，普通行为只调用一次 next。重试只由显式安全策略在完整回滚后开启新作用域。事务内不并行调用共享上下文的处理器。

```csharp
public sealed record Recharge(Guid AccountId, string Channel, string Merchant,
    string PaymentNo, decimal Amount) : ICommand<Receipt>;

public sealed class RechargeHandler(
    IRepository<Account, Guid> accounts, TimeProvider clock)
    : ICommandHandler<Recharge, Receipt>
{
    public async Task<Receipt> HandleAsync(Recharge cmd, CancellationToken ct)
    {
        var account = await accounts.GetAsync(cmd.AccountId, ct);
        account.Credit(cmd.Channel, cmd.Merchant, cmd.PaymentNo,
                       cmd.Amount, clock.GetUtcNow());
        accounts.Update(account);
        return new Receipt(cmd.PaymentNo, account.Balance);
    }
}
```

另一个本地处理器从 AccountCredited 写唯一流水。M4 增加独立本地处理器调用集成发布器。流水和消息用同一业务事实，外层完成前不向调用方确认成功。返回历史结果时读取原流水保存的入账后余额，不能用后续交易改变过的当前余额替代。

## 4. 通用仓储如何减少代码

**只为业务特殊行为写仓储。** 识别聚合与普通实体后提供闭合泛型注册。下列是设计骨架，保留常用重载由共享实现或扩展提供。

```csharp
public interface IReadRepository<T, TId> where T : class, IEntity<TId>
{
    Task<T?> FindAsync(TId id, CancellationToken ct = default);
    Task<T> GetAsync(TId id, CancellationToken ct = default);
    Task<bool> AnyAsync(Expression<Func<T, bool>> filter,
                        CancellationToken ct = default);
    Task<long> CountAsync(Expression<Func<T, bool>> filter,
                          CancellationToken ct = default);
    Task<IReadOnlyList<R>> ListAsync<R>(
        Expression<Func<T, bool>> filter, Expression<Func<T, R>> select,
        CancellationToken ct = default);
}
public interface IRepository<T, TId> : IReadRepository<T, TId>
    where T : class, IAggregateRoot<TId>
{
    Task AddAsync(T entity, CancellationToken ct = default);
    void Update(T entity, long? expectedVersion = null);
    void Remove(T entity, long? expectedVersion = null);
}
public interface ILinqQuery<T> where T : class
{
    IQueryable<T> Query();
}
public sealed record Page<T>(IReadOnlyList<T> Items, long Total);
public sealed record Slice<T>(IReadOnlyList<T> Items, bool HasMore);
```

| 调用层 | 推荐能力 | 约束 |
|---|---|---|
| 常规读取 | Find、Get、按 ID 集合读取、条件存在、计数、单项、列表、投影、Page、Slice | Find 不存在返回空，Get 报统一未找到。越权数据不泄露存在性 |
| 聚合维护 | 加载、添加、更新、删除及逐聚合集合便捷方法 | 显式 Update 表达意图。EF 保留变化检测，避免全图覆盖。批量执行走独立接口 |
| 常用查询组合 | WhereIf、日期范围、白名单排序、分页与分段 | 非 LINQ 实现可用结构化筛选和排序参数，禁止强迫在内存模拟 SQL |
| 复杂读模型 | 独立查询类或 EF 投影 | 保持授权过滤，作用域内物化，返回 DTO。业务规范集中在一处 |

### 示例：一个条件支持列表、汇总、导出

```csharp
public static class LedgerFilters
{
    public static IQueryable<LedgerEntry> ForStatement(
        this IQueryable<LedgerEntry> source, StatementFilter f)
    {
        var query = source.Where(x => x.OccurredAt >= f.FromUtc
                                   && x.OccurredAt <  f.ToUtc);
        if (f.AccountId is Guid id)
            query = query.Where(x => x.AccountId == id);
        return query;
    }
}

var filtered = ledger.Query().ForStatement(filter);
var rows = filtered.OrderByDescending(x => x.OccurredAt)
                   .ThenByDescending(x => x.Id)
                   .Select(x => new LedgerRow(x.Id, x.Amount, x.OccurredAt));

var page = await rows.ToPageAsync(pageNumber, pageSize, ct);
var totalAmount = await filtered.SumAsync(x => x.Amount, ct);
var exportPart = await rows.ToSliceAsync(partNumber, partSize, ct);
```

`ledger` 是已带权限过滤的 `ILinqQuery<LedgerEntry>`。这里演示三个调用方复用同一表达式，各自只执行所需查询。异步物化由 EF 查询扩展提供。业务日期先按时区计算 UTC 左闭右开边界。示例页码从 1 起，页大小配置上限，拒绝负数、溢出和未知排序字段。Page 统计过滤后总行数，Slice 多取一行判断 HasMore 且不发 COUNT。列表与汇总要求同一时点时显式选用一致读方案。高变动数据全量导出需固定快照或稳定边界，游标分页后续扩展。

## 5. 工作单元与批量写

```csharp
public interface IUnitOfWorkContext
{
    void OnFinished(Func<TransactionOutcome, ValueTask> callback);
    bool IsRollbackOnly { get; }
    void MarkRollbackOnly(Exception? cause = null);
    Task SaveChangesAsync(CancellationToken ct = default);
}
public interface IUnitOfWork : IUnitOfWorkContext, IAsyncDisposable
{
    Task CompleteAsync(CancellationToken ct = default);
}
public interface IUnitOfWorkManager
{
    IUnitOfWorkContext? Current { get; }
    ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct = default);
}
```

- 外层管线拥有完成权。内部调用只获得参与视图，不能提前提交。未完成即释放须回滚。提交确认不明时单独报告，不能以 Dispose 成功推断回滚。
- [ADR 0016](adr/0016-domain-event-commands.md) 更新了 EF 的分发顺序。每批先写入当前事务再顺序处理事件，继续保存派生写入。EF 的参与视图通过 `INestedCommandSave` 让管线在内层返回前完成本批。提前保存不写最终幂等完成标记，不发出外部消息。只有最外层决定是否提交。
- `IBulkRepository<T,TId>` 另提供 `UpdateByIdsAsync`、`UpdateWhereAsync`、`DeleteByIdsAsync` 和 `DeleteWhereAsync`。建议以受限字段赋值表达式指定变更，保护租户、标识和版本。返回影响行数，在事务内立即执行。已跟踪同一记录时拒绝混用或显式刷新，避免旧值覆盖。
- 按 ID 模式先去重，空集合安全返回 0。写入后影响行数与唯一目标数不符，整批回滚。按条件模式只操作授权子集。对更新语义需区分数据库的匹配数与变化数，必要时锁定目标再核验。版本列按行推进，可叠加预期版本。批量自身不自动发领域事件，不清空普通聚合队列。

## 6. 幂等、锁与恢复

| 建议契约 | 输入与输出 | 实现要求 |
|---|---|---|
| `IIdempotencyPolicy<T>` / `ICommandLockPolicy<T>` | 分别提供业务幂等规则和命令锁规则 | 两个独立策略类，可分别启用。命令只承载业务参数 |
| `IIdempotencyStore` | Claim、Complete、Release、Inspect | 区分占有、处理中、已完成、指纹冲突及待核实。完成与释放要核验 owner |
| `IDistributedLock` | 返回异步释放的租约与丢锁通知 | 锁持有至最外层事务结果确定或进入核实流程，失锁触发取消 |
| `IHasVersion` | 原始 long 版本、可选预期版本 | 预期版本过期时拒绝保存。默认抛统一冲突，禁止盲目覆盖 |

Trading 建议采用 `(TenantScope, "account.recharge.v1", Channel, Merchant, PaymentNo)` 为幂等键，使用无歧义的分字段编码。指纹规范化账户、币种和最小货币单位金额。相同交易号更换账户或金额必须冲突。流水表同时约束租户、渠道、商户、交易号。无租户应用使用明确的单应用范围，未解析租户不得回退该范围。

```sql
UPDATE Idempotency
   SET State = 'Completed', ReceiptId = @receipt, CompletedUntil = @until
 WHERE ScopeKey = @scope AND Operation = @operation AND BusinessKey = @key
   AND State = 'Processing' AND OwnerId = @owner
```

这是事务内的条件更新示意。以范围、操作和业务键建立唯一约束。业务事务只有在该语句命中一行后才能提交。接管必须条件替换旧 owner，释放同样限定 Processing 和本人。提交确认丢失时从可信主库读取完成记录与对应流水，无法判定时保持待核实。需要防止进程崩溃后超时误接管，交易策略要求先核实，不能只依赖内存标志。Redis 路径另测业务提交后写缓存失败的补偿。

## 7. 集成事件及消费

```csharp
[IntegrationEvent("account.recharged", 1)]
public sealed record AccountRecharged(
    Guid AccountId, string Channel, string Merchant,
    string PaymentNo, decimal Amount) : IIntegrationEvent;

public sealed record Envelope<T>(
    string MessageId, string EventName, int Version,
    DateTimeOffset OccurredAt, T Data, long? TenantId,
    string Source, string? CorrelationId, string? TraceParent)
    where T : IIntegrationEvent;

public interface IIntegrationEventPublisher
{
    Task PublishAsync<T>(T data, PublishOptions options,
                         CancellationToken ct = default) where T : IIntegrationEvent;
    Task PublishImmediateAsync<T>(T data, PublishOptions options,
                                  CancellationToken ct = default) where T : IIntegrationEvent;
}
```

`PublishOptions` 可指定稳定消息标识和原事实发生时间。默认可靠发布返回代表已纳入当前工作单元，无工作单元则必须已独立持久登记。没有实际事务绑定时报错。即时发布需单独调用。

设备组和报表组按组、名称、版本分别注册。重投保持 MessageId。设备组按可信来源、租户、组、契约和 MessageId 去重，再以业务交易键及指令类型建立唯一约束。消费工作单元中的首个显式受保护业务命令可启用业务幂等和命令锁，后续普通嵌套共享它。消费取消、结果未知、不可重试和可重试错误分别映射。确认提交后才能反馈成功。重试耗尽通知应用并保留 Provider 失败记录。

## 8. 上下文、权限与验证

| 入口 | 建议行为 |
|---|---|
| `ICurrentUser.GetId<T>()` | 原始 ID 为 string，缺失或转换失败清晰报错。独立主体标记匿名、系统、服务或用户 |
| `ICurrentTenant`、`ICurrentContext` | 只读当前状态和追踪。Change 作用域退出恢复原值，RunAsync 另建 DI 作用域，先授权再解析连接 |
| `IConnectionStringResolver` | 输入逻辑数据源和有效租户范围，返回选定连接配置。禁止将明文连接写入诊断 |
| `IPermissionChecker` | 支持权限特性和独立策略，失败拒绝访问，缺失实现时报配置错误。必要时结合资源归属检查历史结果 |
| `IInputValidator<T>` | 异步返回字段路径、稳定错误码及参数集合，例如 `Items[2].Amount`。默认 DataAnnotations，嵌套集合设循环保护 |
| `IAuditStore` | 普通操作审计最小字段，按需记录查询。关键变更要求同事务持久化，排除敏感值。失败审计走独立存储路径 |

Web 建议按协议映射输入错误 400、未认证 401、无权限 403、资源不可见 404、并发或指纹冲突 409、意外故障 500。提交待核实返回稳定业务码与可查询引用，禁止提示更换交易号重做。错误码与展示文案分离，默认不返回堆栈、原始 SQL、令牌或请求正文。具体状态映射留给 API 契约评审。

## 9. 实现前必须写成测试的调用路径

1. 同一业务源码先用 Core 和示例存储，再换 EF 注册。验证普通查询无需自定义仓储，运行时 SQL 包含授权条件及稳定排序。
2. 通过公开包编译一个外部 ID Provider。默认和指定名称分别解析，配置错误在启动时报告。
3. 两次提前保存、二级本地事件、一次最终完成。断言事件各处理一次，回滚后无业务数据。
4. 撤销权限后用原支付号重试，验证不会泄露原回执。越权批量写全部回滚。
5. 分别丢失数据库提交确认和消费成功确认。核对交易流水、消息标识及指令去重，详见[首版范围评审](NexDDD-首版范围评审.md)。
