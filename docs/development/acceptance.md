# NexDDD 2.0 候选评审

**M5 候选验收通过。** 2026-12-16 在隔离环境完成 21 项任务及 T01–T14 的适用组合验证。PostgreSQL、SQL Server、MySQL 分别通过持久化复验。可靠消息只验收 PostgreSQL 与 CAP、RabbitMQ 的组合。人大金仓是独立专项，尚未取得实库证据。本次结论用于代码评审，未正式发布。

本次复验以本地 `develop-2.0` 的 `5a3be1e` 为代码基线。1.x 对照点为 `bc18d6c`，GitHub 设计包对应 `origin/develop-2.0` 的 `62cb361`。已核对 15 份 ADR、133 项决策与 21 项任务的主责关系。该检查只验证索引完整性，具体行为以实现、测试和环境记录为准。分支没有推送或合并，未修改 master，未发布 NuGet 包。

## 如何复验

需要 .NET SDK 10.0.405、.NET 8 运行时、Bash、Python 3、OpenSSL、Linux 本机 Docker 和还原依赖的网络。容器仅绑定回环地址，运行时创建临时凭据。下列全套命令会在隔离容器中启动 SQL Server 2022 Developer。只供有权使用且已接受微软许可的使用者在仓库根目录执行，变量只对该命令生效。

```bash
ACCEPT_EULA=Y python3 v2/eng/verify_candidate.py
```

[复验入口](../../v2/eng/verify_candidate.py)为每轮创建 `v2/artifacts/acceptance/<UTC时间>/`，写入各环境的 TRX 及 summary.json。汇总含源代码提交、测试名称、各步退出码、包校验值和未验证项。普通测试中需外部服务的用例单独核对，在对应环境必须按名称全部通过。失败返回非零。若未确认 SQL Server 许可，脚本继续完成其他验证后返回 2。性能基准另按[性能报告](performance.md)独立运行，避免并行测试影响计时。

仅需复查 SQL Server 时，可以运行以下命令。第一次真实执行中，独立连接在未提交写锁上等待，导致一项测试超时。修复将观察语句设为立即返回锁冲突，要求错误号恰为 1222，提交后原观察作用域和新作用域都须读到同一订单。未修改业务事务和数据库隔离配置。详见[数据库版本、生成的 SQL 与事务复核](database-matrix.md)。

```bash
bash v2/eng/verify.sh
ACCEPT_EULA=Y bash v2/eng/with-database.sh sqlserver
```

## 变更与追溯

| 范围 | 代表提交 | 交付与复查 |
|---|---|---|
| 基线、核心和注册 | aca9512、9f6efa8、4400a74、6ab07e9、357f77a、683d2c1、a1f1ce9 | [基线和负例](M1-01-03.md)、命令与查询分发、顺序事件、上下文、命名 Provider、验证和外部扩展 |
| 持久化与账务 | bceed08、448bc42、5593e04、88e8854、2673b40、c4e88eb、7a8996c、07eb3aa、f58bb2e、5a3be1e | [数据库矩阵](database-matrix.md)、聚合仓储、条件写入、嵌套回滚、幂等、断线核实和显式重算 |
| 企业应用 | 5fb9659、9451e1c、aef2ffb、c837656 | [隔离和数据权限](tenancy.md)、[Web、缓存、凭证和审计](web.md) |
| 跨服务集成 | 8334354、8eb7730、b1b2280 | [Redis](redis.md) 及 [CAP 事务、重投和消费恢复](messaging.md) |
| 候选与回退 | 929939e、f444b2b、46993f1、2dd8213、当前评审提交 | [追踪和性能](performance.md)、[候选包与迁移](candidate.md)、自动化复验及本报告 |

1.x 原有硬编码连接信息已从本分支旧测试宿主移出。未检验凭据有效性或改写历史。若曾有效或被复用，仍须由服务负责人轮换并核查访问。2.0 独立构建，Core 的两个直接包为 Microsoft.Extensions.DependencyInjection.Abstractions 与 Microsoft.Extensions.Logging.Abstractions 10.0.0，无第三方传递包。领域代码独立用 BCL 编译。公开参考程序集和非法依赖负例见 [CoreBoundaryTests](../../v2/tests/NexDDD.Architecture.Tests/CoreBoundaryTests.cs)。

## 复验结果

2026-12-16 的[逐例结果与哈希清单](acceptance-results.json)记录源代码提交、各环境结果及未验项。Release 解决方案构建 0 警告、0 错误。索引、常规测试、三库、Redis、CAP、独立包消费及迁移共 9 步均返回 0，汇总命令退出码 0，未验列表为空。NuGet 对未附包内说明的可选包给出建议，未影响本地还原或构建。

另用临时副本反向检查索引脚本。将 Q66 指向错误主任务、将 T09 的通过状态改为未通过、替换 M1-03 的记录路径，三者均被拒绝。验收表按计划保留 14 条原始定义，实测结果追加在其后。SQL Server 新增 13 条记录，包含同一场景下的不同故障路径。

| 环境 | 通过 | 跳过或缺少证据 |
|---|---|---|
| 常规 Release | 32 项，含架构 7、Core 19、SQL Server 离线 3、消费注册 1、Web 2 | 26 项需要临时服务，逐例另跑 |
| PostgreSQL 17.12、Npgsql EF 10.0.4 | 21 项实库，另有 3 项离线翻译 | 0 |
| MySQL 8.4.13、MySql.EntityFrameworkCore 10.0.12 | 21 项实库，另有 3 项离线翻译 | 0 |
| SQL Server 2022 Developer 16.00.4335、EF SQL Server 10.0.16 | 21 项实库，另有 3 项离线翻译 | 0 |
| Redis 7.4.12 与 PostgreSQL | 3 项，含续约失锁和独立完成失败 | 0 |
| CAP 10.1.0、PostgreSQL、RabbitMQ 4.4.2，消费使用 Redis | 3 项，含两项多步骤故障验证与一项注册检查 | 0 |

另从 Git 提取 `v2/`、`src/NexDDD.Core/`、根目录 Directory.Build.props 和 Directory.Build.targets、设计与开发记录，在空目录中检查全部 35 个项目引用，并按以下步骤构建评审源码。2.0 Release 构建无警告和错误。1.x 回调构建成功，旧版 Core 有 311 条警告，以可空引用为主，未修改旧版领域代码。评审源码仅含迁移演练需要的 1.x Core，完整历史工程见仓库。

```bash
cd v2
dotnet restore NexDDD.slnx -m:1 --configfile NuGet.config
dotnet build NexDDD.slnx --no-restore -c Release -m:1
dotnet build tests/Fixtures/LegacyCallback -m:1 -c Release --configfile NuGet.config
```

按测试名核对，常规套件跳过的 21 个数据库、3 个 Redis、2 个消息用例均在对应的可用环境补跑。合并后 58 个不同测试名全部有通过记录。三个引擎使用相同的 21 个实库用例，另有重复离线检查，不把重复执行计为新用例。普通审计、关键写入失败、取消、丢失确认等预期故障需同时满足数据库断言。离线翻译已核对 SQL Server 在集合更新中使用的 `CAST(1 AS bigint)`，见[生成的 SQL 与反例](database-matrix.md#sql-server-版本递增断言复核)。原始记录按环境保留在[验收表](../nexddd-2.0/docs/T01-T14-验收记录.csv)。

## T01–T14 复核

| 编号 | 实际观察 | 证据 |
|---|---|---|
| T01、T02 | 同键并发返回处理中，完成后返回 300，只有一笔流水。更改金额被拒绝 | 三库 TradingTests |
| T03 | 同版本两笔入账发生一次冲突。显式重算后余额 350，两笔流水 | 三库 TradingTests，含默认冲突与可选重试 |
| T04 | 提前保存后内层失败，捕获异常仍不能提交。业务、完成标记、关键审计和待发均撤销 | 三库本地验证，完整组合见 PublicationTests |
| T05 | 旧执行者无法完成或清除新占位，原事务回滚 | 三库 TradingTests |
| T06 | TCP 中断后可核实则恢复 300，不可读则报告未决，重放后仍一笔流水 | 三库 CommitDisconnectTests 和 TradingTests |
| T07 | 普通审计失败告警，关键审计失败同时回滚业务和已登记消息 | 三库 AuditTests，完整组合见 PublicationTests |
| T08 | 共库与独库交替，98 个合法和 2 个越界 ID 整批拒绝。条件更新只改 98 行并推进版本 | 三库 IsolationTests 和 RoutingTests |
| T09 | 登记失败无可投消息。子进程提交后退出，恢复沿用原标识、时间和快照 | PostgreSQL 与 CAP 的 PublicationTests |
| T10 | 确认丢失并换消息号重复发送，设备指令唯一，报表组独立处理 | ConsumptionTests |
| T11 | 保存后取消，重试放行前核查 CAP 未报告成功，设备指令无残留。重试恢复 | ConsumptionTests |
| T12 | 非 HTTP 嵌套路径、上海跨日和 UTC 时刻一致，投递恢复保留原事实时间 | ValidationTests、三库 AuditTests、PostgreSQL 与 CAP 的 PublicationTests |
| T13、T14 | 撤权后拒绝历史回执。列表、导出及汇总按可见范围隔离 | 三库 TradingTests、CacheTests |

扣费反例另行验证。200 扣 80 后重放仍为 120，再扣 150 被拒绝。另一个账户并发扣两笔 150 仅成功一笔，余额 50。

## 交付边界

- [9 个本地候选](../../v2/eng/candidate-packages.txt)为 8 个运行库和 1 个模板，版本 2.0.0-alpha.1。包和 SHA256SUMS 位于 `v2/artifacts/candidate/2.0.0-alpha.1/`，不进入 Git。空缓存与独立本地源验证 Basic、Basic.Database、Trading、WaterWorks 和 Combined。API 与消息示例另在隔离服务中复验。
- 只对 PostgreSQL 与 CAP PostgreSQL 存储、RabbitMQ 传输的组合取得完整消息证据。MySQL 与 SQL Server 的 CAP 事务绑定没有实现和验收。Redis 不能代替账务同事务完成标记。设备验证止于本地待执行指令，不调用真实设备或支付渠道。
- 人大金仓候选驱动只完成还原。需指定版本、兼容模式、厂商支持的 EF 驱动和独立库。该专项不作为其余组合的通过条件。Snowflake、FluentValidation、OpenIddict 未随本批交付，历史项目中的相关依赖不代表 2.0 支持。
- 回退覆盖单租户写入权切换和旧渠道迟到回调。正式切换前还需核对各业务系统标识映射、未决占位、在途消息、历史流水与旧版读取能力。性能基线只代表本次隔离主机，未设置生产阈值。
