# M1-06 数据库兼容性探测

Linux x64，.NET SDK 10.0.405，EF Core 10.0.16。仅记录实际探测到的能力，后续仓储、并发和消息验证分别取证。

| 数据库 | 驱动及版本 | 还原 | 建连、建表 | 先回滚再提交，重开连接读取 |
|---|---|---|---|---|
| PostgreSQL 17.12 | Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4 | 成功 | 成功 | 通过 |
| SQL Server 2022 Developer 16.00.4335 | Microsoft.EntityFrameworkCore.SqlServer 10.0.16 | 成功 | 成功 | 通过 |
| MySQL Community 8.4.13 | MySql.EntityFrameworkCore 10.0.12 | 成功 | 成功 | 通过 |
| 人大金仓，目标版本和兼容模式未提供 | 候选 Kingbase.EntityFrameworkCore 10.0.0-alpha.3，传递依赖 Kdbndp_V9 10.0.1.703 | 独立临时项目还原成功 | 未运行 | 未运行，待确认目标环境与受支持驱动 |

在 v2 目录运行下列命令。隔离脚本只在本机动态端口监听，自动创建随机凭据和临时容器，退出时停止容器。SQL Server 分支仅供已在相应环境接受微软条款的使用者显式设置 ACCEPT_EULA=Y 后使用。未选择引擎时，常规测试套件显示跳过，须另外执行数据库套件。

```bash
dotnet restore NexDDD.slnx -m:1
dotnet build NexDDD.slnx -c Release --no-restore -m:1
bash eng/with-database.sh postgres
# 仅在有权使用且已确认许可时运行下一行。
ACCEPT_EULA=Y bash eng/with-database.sh sqlserver
bash eng/with-database.sh mysql
```

DatabaseProbe 在各库执行同一脚本。写入 10.25 后回滚，再开上下文验证无记录。写入 20.37 后提交，再开上下文核对唯一金额。三个实例各运行 1 项，0 失败、0 跳过。

2026-12-16 在隔离容器实际连接 SQL Server 2022 Developer，驱动报告 16.00.4335。所用 `mcr.microsoft.com/mssql/server:2022-latest` 镜像摘要为 `sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff`。仅在验收进程中设置许可变量，没有修改宿主全局设置。

金仓候选包仅在临时 net10.0 工程通过 nuget.org 还原，与 Microsoft.EntityFrameworkCore.Relational 10.0.16 一同解析。该包是预览版本，未加入框架依赖。需要提供目标版本、兼容模式、厂商确认的驱动及独立测试库，再执行同一组建表、事务与并发验证。人大金仓作为独立专项保留，未列入本次支持范围。

## M2-01 与 M2-02 仓储及复用查询

测试项目为 `v2/tests/NexDDD.Database.Tests`。数据库生命周期和复跑命令沿用上方脚本。在 v2 中单独启动 Basic 的 PostgreSQL 模式可以验证增删改查、排序、分页和汇总。

```bash
bash eng/with-database.sh postgres dotnet run -c Release --no-build --project samples/NexDDD.Samples.Basic.Database
```

在业务映射之后调用 `model.ConfigureNexDDD()`。用 `IRepository<T, TId>` 加载受跟踪聚合，调用聚合方法及 Update，工作单元负责保存。传入脱离跟踪的整图会被拒绝。普通实体使用 `IReadRepository<T, TId>`，组合查询使用 `ILinqQuery<T>`。排序应通过白名单并以唯一键打破并列。页码从 1 起，默认最大页大小为 500，可用 maxPageSize 调整。Page 使用两条 SQL，Slice 多读取一行。可复用条件使用表达式树，WhereAny 空条件返回空集，WhereAll 空条件不改变过滤范围。

## M2-03 与 M2-04 工作单元及账务

在 v2 中可单独运行 PostgreSQL 交易示例。只使用脚本提供的临时数据库，不连接支付渠道。

```bash
bash eng/with-database.sh postgres dotnet run -c Release --no-build --project samples/NexDDD.Samples.Trading
```

按验证、数据库占位、工作单元的顺序注册。领域变更及流水在业务事务中写入，完成标记必须匹配执行者和处理中状态。交易策略默认超时后要求核实。已完成的请求只从原始流水重建回执。使用独立作用域核实提交确认丢失，无法确认时不释放占位。测试中在 EF 确认真实提交后注入 IOException，这验证了应用对丢失确认的处理，尚未验证物理网络分区。并发测试使用异步屏障而非时间延迟。重试由业务在确认并发冲突回滚后显式开启新作用域。

- TradingTests.T01AndT02 验证并发重复、原回执和金额冲突。
- T03 校验双写冲突、重读后重算和两条流水。另有重复扣费、余额不足、同一余额并发扣费的反向用例。
- T04 和 UnitOfWorkTests 验证内部失败、提前保存与仅回滚语义。完整 T04 另由 PostgreSQL 与 CAP 组合复验。
- T05 验证部分写入后的超时接管、旧执行者提交失败且不能释放新占位。
- T06 分别模拟确认丢失后证据可用与不可用。二次调用通过业务明细恢复原回执。

## M2-05 集合写入

BulkTests 在 PostgreSQL 17.12、SQL Server 2022 Developer 16.00.4335 和 MySQL 8.4.13 分别实测。三库执行 3 个去重后 ID 只命中 2 个时均整批回滚。成功传入 2、1、1 更新 2 行，旧版本条件更新 0 行，按条件删除 1 行。普通聚合 4 的领域事件单独保留。目标已跟踪、独立批量操作有待保存变更时均拒绝。

以下为三库实际生成的语句片段。省略部分审计字段，参数值未展开。

```sql
UPDATE "Stock" AS s SET "Quantity" = @p, "Version" = s."Version" + 1 WHERE s."Id" = ANY (@keys)
UPDATE [s] SET [s].[Quantity] = @p, [s].[Version] = [s].[Version] + CAST(1 AS bigint) FROM [Stock] AS [s] WHERE [s].[Id] IN (@keys1, @keys2, @keys3)
UPDATE `Stock` AS `s` SET `Quantity` = @p, `Version` = `s`.`Version` + 1 WHERE `s`.`Id` IN (@keys1, @keys2, @keys3)
```

## SQL Server 真实执行与事务可见性

2026-12-16 首次执行 24 项，23 项通过，UnitOfWorkTests 在独立读连接上等待写事务释放锁，约 30 秒后发生命令超时。测试按顺序先等读取再提交，导致写入一方无法及时释放锁。复核后只修改观察语句及其断言，保持业务实现和数据库隔离配置不变。

复跑使用独立作用域，先确认订单 5 不存在。命令提前保存后，写事务内能够读取订单。SQL Server 的观察语句使用 `WITH (READCOMMITTEDLOCK, NOWAIT)`，明确要求收到错误 1222。普通命令超时或其他异常均不能通过。PostgreSQL 和 MySQL 的独立作用域此时仍看不到新行。最终提交后，原观察作用域和新作用域均须读到订单。未完成就释放的订单 6 必须不存在。

修复后 SQL Server 套件 24 项通过，0 跳过。21 项连接真实数据库，3 项仅核对驱动翻译。QueryTests 捕获 `ORDER BY [e].[Amount], [e].[Id] OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY`，分段无总量查询。T08 的写入条件同时包含 TenantId、Department、IsDeleted 和 Version，越界整批回滚，条件更新仅命中 98 行。

## 候选复验补充

- 新增 CommitDisconnectTests，在本机临时端口透传隔离测试连接。业务提交前用 EF 回调标记，下一个数据库响应到达后断开连接，不把该响应交给驱动。关闭连接池，用未经中转的独立连接复查。三个目标数据库在可读取明细时均返回 300，临时禁用回执读取时返回 Uncertain。两种情况重放均只保留一笔流水，余额 300、版本 2。保留原先的提交后异常注入用例。
- SqlServerTranslationTests 仅在内存中使用正式驱动生成 DDL 和 SQL，验证业务标识、交易唯一索引、金额精度、版本并发标记、幂等表、审计表、分页和执行者条件及集合更新。三项均通过，单独统计。实际执行与事务行为见上方实库结果。
- 隔离 SQL Server 脚本在并行测试前准备共用库。确认许可后在 v2 运行 `bash eng/with-database.sh sqlserver`，记录实际服务版本、建表与回滚、受影响行数、隔离及故障恢复结果。未确认许可时该脚本在创建容器前退出，状态为 2。

## Q66 显式并发重试

默认的 `ICommandDispatcher.SendAsync` 继续抛出 ConcurrencyConflictException。若命令可重算、每次调用仍使用同一业务键且没有不可撤销的外部副作用，入口可以显式解析 `IConcurrencyRetry`，调用 `await retry.SendAsync(command, maxRetries: 1, ct)`。次数不含首次执行。服务要求工作单元配置，禁止在已经开始的命令或事务中另行开启重试。每次尝试在新依赖作用域重走授权、验证、占位和事务，业务处理器重新读取当前版本。依赖请求数据的服务应从可信上下文读取信息。

只有捕获到并发冲突且本次工作单元确认回滚，才会开始下一次尝试。未知提交、业务拒绝和取消均不会触发重算。用户表单中的预期版本冲突通常应直接交给调用方处理。T03 对照默认冲突和显式重试，T06 验证无法读取回执时仍报告待核实。

## Q31、Q41 与 Q42 仓储便捷方法

`SingleOrDefaultAsync` 在数据库端检查唯一匹配，找不到时返回空，多条时抛错。`AnyAsync()`、`CountAsync()` 与按条件 `ListAsync` 使用相同读范围。EF 的排序、首尾、极值和分组通过受限 `ILinqQuery<T>.Query()` 组合。时间点可用 `WhereInPeriod(x => x.OccurredAt, from, until)`，内部按 UTC 比较，左闭右开。

`UpdateRange` 和 `RemoveRange` 对每个已加载聚合分别执行普通操作，`RemoveByIdAsync` 先加载，再使用同一仓储登记移除。它们都不自行保存。RepositoryTests 还故意省略一次 Update 来确认 EF 的变化检测仍然生效。需要数据库直接执行集合写入时请使用 IBulkRepository。

## SQL Server 版本递增断言复核

用 `dotnet test tests/NexDDD.Database.Tests -m:1 -c Release --filter FullyQualifiedName~SqlServerTranslationTests --logger "console;verbosity=detailed"` 在 v2 单独复验。第三项测试拦截 EF 生成的批量写命令，阻止建立连接并在实际执行之前抛出携带语句的专用异常。该测试不返回影响行数。驱动 10.0.16 实际生成了以下文本。

```sql
UPDATE [a]
SET [a].[Version] = [a].[Version] + CAST(1 AS bigint)
FROM [Account] AS [a]
WHERE [a].[Id] IN (@accounts1, @accounts2) AND [a].[Version] = CAST(3 AS bigint)
```

原断言仅查找字符串 ` + 1`，在上述语句上失败，同时可能把加 10 当成加 1。BulkTests 与 IsolationTests 现共用 VersionSql，核对目标列、右侧原列及确切的增量。保留数据库中的实际版本、行数、租户谓词与回滚断言。三种驱动的实库测试均已通过。

## M6 幂等契约与资金回执

- 每次 Claim 使用新的随机执行者。未到期且相同指纹时返回 Processing 或 Completed，指纹不同为 Conflict。Processing 即使超时仍校验指纹，默认 Uncertain。仅明确允许、能够阻止旧执行者提交的业务才可接管。资金业务和消费默认不接管。
- 已完成的 Until 小于等于当前时间后，无须等待物理清理。任意新指纹均可参与重新领取。数据库条件更新和 Redis 单次 Lua 操作同时写入所有者、指纹、期限、处理中状态。迟到完成被拒，迟到释放没有效果。UTC 时钟应保持同步，Redis 的比较粒度为毫秒。
- 数据库在独立上下文登记占位，提交时在业务事务内更新完成状态。Redis 完成标记与业务数据库之间存在故障窗口，须有独立凭证核对。不可用 Redis 代替交易流水唯一约束。
- AddDatabaseIdempotency 同时登记 IDatabaseIdempotencyCleanup。由宿主按库显式调度，每次在已授权数据源作用域调用 `await sp.GetRequiredService<IDatabaseIdempotencyCleanup>().DeleteExpiredAsync(200, ct)`。范围 1–1000，默认 200。按过期时间及键选择，再按键、状态与截止时间删除。并发时实际删除数可少于选中数。按积压量、锁等待和业务低峰调整周期，限制每轮批次。共库中技术键是不可逆摘要，此任务覆盖该物理库的所有分区，授权给库级维护任务。禁止把它开放给普通租户。超时 Processing 只走[核实恢复](messaging.md)。
- Trading 使用 Scope、Channel、Merchant、PaymentNo 唯一索引。技术记录过期或清理后先投影同笔流水，核对账户、金额、借贷方向，返回交易当时余额。参数变化拒绝。业务流水保留周期须满足资金对账和支付重试要求。唯一索引同时应对读后并发写的竞争，冲突方须回滚后再读。

## M6 交易对账查询

[PaymentReport](../../v2/samples/NexDDD.Samples.Trading/Application/PaymentReport.cs) 直接注入默认 ILinqQuery，按已核实分区、左闭右开时间区间及账户、渠道可选条件生成查询。先限定可见范围，再按白名单时间或金额排序，以唯一标识打破并列。列表投影支付号、时间和净额。单项用默认 IReadRepository 的 FindAsync、SingleOrDefaultAsync 或 GetAsync，集合用 ListAsync、FindManyAsync。组合条件可用 WhereAny、WhereAll。普通聚合根直接注入 IRepository，无需新增空接口。

```csharp
var filter = new StatementFilter(from, until, accountId, channel);
var ordered = report.Rows(filter, "amount");
var page = await ordered.ToPageAsync(1, 20, ct);
var slice = await ordered.ToSliceAsync(1, 20, ct);
var net = await report.Filter(filter).SumAsync(x => x.Debit ? -x.Amount : x.Amount, ct);
await foreach (var item in ordered.AsAsyncEnumerable().WithCancellation(ct))
    await writeRow(item, ct);
```

页面需要总数时用 Page，连续加载用 Slice。两者按需选择。导出直接枚举投影，避免逐行加载账户或跟踪实体。统计、AnyAsync、CountAsync 直接在过滤后的源上调用。查询依赖当前作用域，结束前应完成枚举。示例是单应用账务，租户业务还须使用 TenantDbContext 和 IDataRule。ILinqQuery 面向受信应用代码，禁止把任意查询、过滤器关闭或排序表达式交给外部客户端。

集合新增用 AddRangeAsync 在同一工作单元登记，多次调用 AddAsync 后统一保存，保留租户校验、版本、审计和已有聚合事件。它不生成新事件，也不保证单条 INSERT。批量更新删除用 IBulkRepository，条件写入受限于写规则，显式 ID 集必须全匹配，不自动创建事件。带版本条件时检查预期版本，集合更新自动推进版本。需要逐项业务联动的操作使用聚合。不可用 ExecuteUpdate 直接绕开保护。
