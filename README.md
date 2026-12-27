# NexDDD 2.0

2026-12-17 · Q1–Q133 · 15 份架构决策 · M1–M5 的 21 项任务 · M6 的 7 项改造 · T01–T14

NexDDD 是面向企业内部系统的轻量级 .NET DDD 应用开发框架。2.0 在 [v2](v2/) 中独立开发，仓库根目录的 [NexDDD.Framework.sln](NexDDD.Framework.sln) 和 [原有指南](docs/README.md) 对应 1.x。

## 第一次使用 2.0

**[快速开始 · 创建第一个博客 API](docs/nexddd-2.0/guide/02-getting-started.md)** 从创建 Web 项目讲到命令、聚合、领域事件和查询。想先看结果，在仓库根目录用 .NET SDK 10.0.405 启动示例，再按教程发送 POST 和 GET。首次还原需要访问 NuGet，无需数据库或 Docker。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Blog.Api -c Release --no-launch-profile -- --urls http://127.0.0.1:5189
```

想先运行控制台，在 `v2` 下执行 `dotnet run --project samples/NexDDD.Samples.Inventory -c Release`。从 10 只水表领用 3 只后，失败的两次尝试不会改变库存，最终剩余 7 只。

[2.0 使用指南与示例目录](v2/README.md) · [博客进阶，接入 EF Core、幂等与命令锁](docs/nexddd-2.0/guide/blog-persistence.md) · [库存领用](docs/nexddd-2.0/guide/inventory.md) · [商品 API](docs/nexddd-2.0/guide/web.md) · [仓储、分页与交易](docs/nexddd-2.0/guide/persistence.md)

## 从内部候选包接入

使用 .NET 10 SDK、Bash 和可信的离线包目录。前两条路线按[首次接入](docs/development/M10-start.md)设置 FEED。下列命令从仓库根目录运行。只需选择一条路线。

| 目标 | 包与环境 | 第一条命令 | 预期与常见错误 |
|---|---|---|---|
| 内存示例 | 本地模板、Core、微软 DI，无需数据库 | `bash v2/tests/MeterRegistry/start.sh memory` | 创建并查询商品“水表”。缺包时核对 FEED 和内存清单 |
| 普通 PostgreSQL 模块 | Core、EF Provider、微软 DI、Npgsql EF，另需本机 Docker、OpenSSL 与 PostgreSQL 17 镜像 | `bash v2/tests/MeterRegistry/start.sh database` | 建档、查询、冲突与 85 次断言通过。缺 ITenantAccess 时检查 AddMultiTenancy |
| 可靠消息 | 增加 CAP PostgreSQL 适配、CAP RabbitMQ 和 Redis Provider，使用 PostgreSQL、RabbitMQ、Redis 隔离镜像及 Python 3 | `bash v2/eng/verify.sh && python3 v2/eng/verify_water.py functional /tmp/water-trial.json` | 输出独立应用逐笔核对通过。用新文件名，原包缺失时按[候选指南](docs/development/candidate.md)配置 NEXDDD_HISTORY_FEED |

[档案成本对照](docs/development/M10-cost.md) · [业务团队试用表](docs/development/M10-feedback.md) · [可靠消息与核实](docs/development/M9-water.md) · [旧库迁移](docs/development/M7-pilot.md)

## 当前内部试点

当前候选版本 `2.0.0-alpha.3`，本地候选包 10 个。仅用于隔离验证。历史接入及升级基线为 [M7 原包](docs/development/M7-acceptance.md)。未公开发布。

[事务与领域事件](docs/nexddd-2.0/guide/persistence.md) · [M11 事务决策](docs/nexddd-2.0/docs/adr/0016-domain-event-commands.md) · [M11 验收与死锁实验](docs/development/M11-acceptance.md)

- [M10 验收与内部 Beta 建议](docs/development/M10-acceptance.md) · [逐例数据](docs/development/M10-results.json) · [进度与失败修复](docs/development/M10-progress.md)
- [M9 交接、逐笔对账与性能对照](docs/development/M9-acceptance.md) · [水电表应用复跑](docs/development/M9-water.md) · [逐例结果](docs/development/M9-results.json) · [进度](docs/development/M9-progress.md)
- [M8 验收与内部试点建议](docs/development/M8-acceptance.md) · [分组测试、故障与性能数据](docs/development/M8-results.json) · [开发进度](docs/development/M8-progress.md)
- [快速开始与候选包](docs/development/candidate.md) · [构建版本](v2/Directory.Build.props) · [包清单](v2/eng/candidate-packages.txt) · [从空目录接入水电表](docs/development/M8-onboarding.md)
- 默认模板只依赖 Core 及微软 DI。按需选择 [EF Core 数据访问](docs/development/database-matrix.md)、[Redis](docs/development/redis.md)、[CAP](docs/development/messaging.md)、[Snowflake](v2/src/Providers/NexDDD.Provider.Snowflake/README.md)、[Web 与缓存](docs/development/web.md)及[诊断](docs/development/performance.md)。
- [存量库升级与限制](docs/development/M7-pilot.md) · [自定义扩展](docs/development/provider-development-guide.md)。业务数据库验证 PostgreSQL、SQL Server 和 MySQL。CAP 同事务适配仅覆盖 PostgreSQL，Redis 与业务库不保证原子提交。人大金仓待独立验证，不声明支持。

## 运行 2.0

准备 .NET SDK 10.0.405、Bash 和 Python 3。在仓库根目录执行以下命令。

```bash
bash v2/eng/verify.sh
cd v2
dotnet run --project samples/NexDDD.Samples.Basic -c Release --no-build
```

验证脚本构建项目，执行单元和架构测试，然后在仓库外使用本地 NuGet 包运行 Basic。示例在内存中创建商品、领取创建事件并按标识查询，不需要数据库或 Web 宿主。

## 历史里程碑

[历史 M5](docs/development/acceptance.md) · [历史 M6](docs/development/M6-acceptance.md) · [M7](docs/development/M7-acceptance.md)

| 阶段 | 复验说明 |
|---|---|
| M1 | [基线与依赖边界](docs/development/M1-01-03.md) |
| M2 | [数据库矩阵、CRUD、账务、并发和幂等](docs/development/database-matrix.md) |
| M3 | [租户和写保护](docs/development/tenancy.md)、[Web、缓存和审计](docs/development/web.md) |
| M4 | [Redis](docs/development/redis.md)、[CAP 发布和消费](docs/development/messaging.md) |
| M5 | [诊断和性能](docs/development/performance.md)、[候选包与迁移演练](docs/development/candidate.md) |

回归入口为 `python3 v2/eng/verify_candidate.py`。全套复验包含 SQL Server 2022 Developer，需要在确认微软许可后为该命令设置 `ACCEPT_EULA=Y`。省略时可复验其他组合，脚本以 2 退出。详见[M5 验收报告](docs/development/acceptance.md)和[交接记录](docs/nexddd-2.0/PROGRESS.md)。数据库、消息和迁移脚本要求本机 Docker、OpenSSL 及相应镜像。回退演练还需 .NET 8 运行时。

## 从哪里开始

- 阅读整体边界和充值事务，参见 [NexDDD-2.0-总体架构设计](docs/nexddd-2.0/docs/NexDDD-2.0-总体架构设计.md)。
- 组织解决方案和包依赖，参见 [NexDDD-2.0-项目及模块目录规范](docs/nexddd-2.0/docs/NexDDD-2.0-项目及模块目录规范.md)。
- 评审开发者调用方式，参见 [NexDDD-2.0-核心API设计](docs/nexddd-2.0/docs/NexDDD-2.0-核心API设计.md)。
- 规划 1.x 迁移和回退，参见 [NexDDD-1.x-to-2.0-重构迁移方案](docs/nexddd-2.0/docs/NexDDD-1.x-to-2.0-重构迁移方案.md)。
- 查看开发顺序与完成标准，参见 [NexDDD-2.0-分阶段开发任务清单](docs/nexddd-2.0/docs/NexDDD-2.0-分阶段开发任务清单.md)。
- 核对首版范围及业务结果，参见 [NexDDD-首版范围评审](docs/nexddd-2.0/docs/NexDDD-首版范围评审.md)。

## 可直接用于跟踪的表格

- [决策与任务对照](docs/nexddd-2.0/docs/Q1-Q133-决策与任务对照.csv)给每一项决定指定主任务。跨阶段能力仍须结合其余任务验收。
- [开发任务跟踪](docs/nexddd-2.0/docs/M1-M5-开发任务跟踪.csv)保留前置依赖、完成标准、状态、负责人和证据位置。
- [验收记录](docs/nexddd-2.0/docs/T01-T14-验收记录.csv)保留原始用例，并追加实际环境、提交和验证结果。

## 历史决策

[统一用语](docs/nexddd-2.0/CONTEXT.md)解释框架概念。前十四轮按原文保留，旧记录中的待定事项以之后明确该问题的决策为准。目录、C# 签名、分支名及任务编号属于本次设计建议。

| 决策编号 | 架构记录 |
|---|---|
| Q1–Q5 | [0001 · NexDDD 核心独立于第三方组件，基础设施通过 Provider 扩展](docs/nexddd-2.0/docs/adr/0001-core-dependencies.md) |
| Q6–Q12 | [0002 · 一个核心包按模块组织，外部实现通过统一 Builder 组合](docs/nexddd-2.0/docs/adr/0002-core-modules-and-providers.md) |
| Q13–Q20 | [0003 · 领域模型按接口接入，应用层创建实体时传入标识](docs/nexddd-2.0/docs/adr/0003-domain-model.md) |
| Q21–Q29 | [0004 · 命令与查询独立分发，管线按注册顺序执行，领域事件在外层保存前处理](docs/nexddd-2.0/docs/adr/0004-dispatch-and-pipelines.md) |
| Q30–Q39 | [0005 · 保留完整通用仓储，按能力扩展 EF Core，统一显式更新与工作单元边界](docs/nexddd-2.0/docs/adr/0005-repositories-and-unit-of-work.md) |
| Q40–Q47 | [0006 · 默认仓储、查询复用与工作单元保存规则](docs/nexddd-2.0/docs/adr/0006-repository-behaviors.md) |
| Q48–Q57 | [0007 · 命令幂等、乐观并发与分布式锁独立组合](docs/nexddd-2.0/docs/adr/0007-idempotency-concurrency-and-locks.md) |
| Q58–Q67 | [0008 · 幂等超时恢复、丢锁处理与并发版本管理](docs/nexddd-2.0/docs/adr/0008-idempotency-recovery-and-versioning.md) |
| Q68–Q77 | [0009 · 集成事件显式发布，可靠投递由 Provider 实现](docs/nexddd-2.0/docs/adr/0009-integration-events-and-delivery.md) |
| Q78–Q87 | [0010 · 消息信封、事务登记、消费管线与失败恢复](docs/nexddd-2.0/docs/adr/0010-message-contracts-and-consumption.md) |
| Q88–Q97 | [0011 · 可选多租户、统一上下文与可扩展的数据权限](docs/nexddd-2.0/docs/adr/0011-multi-tenancy-and-data-access.md) |
| Q98–Q107 | [0012 · 操作主体、租户作用域与数据写入保护](docs/nexddd-2.0/docs/adr/0012-actors-tenant-scopes-and-write-guards.md) |
| Q108–Q117 | [0013 · 认证授权、分层审计与可替换的错误响应](docs/nexddd-2.0/docs/adr/0013-authorization-auditing-and-errors.md) |
| Q118–Q127 | [0014 · 输入验证、缓存、标识、时间与基础诊断](docs/nexddd-2.0/docs/adr/0014-application-services-and-diagnostics.md) |
| Q128–Q133 | [0015 · NexDDD 2.0 版本、示例与交付边界](docs/nexddd-2.0/docs/adr/0015-version-and-delivery.md) |
