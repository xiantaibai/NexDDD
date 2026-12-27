# NexDDD 2.0 设计包

2026-12-15 · Q1–Q133 · 15 份架构决策 · 21 项开发任务 · 14 个验收场景

**轻量级 .NET DDD 应用开发框架**。从[持续计划](PLAN.md)和[进度](PROGRESS.md)恢复开发，历史设计描述的是目标行为。分环境实测结果见[候选验收报告](../development/acceptance.md)。

## 从哪里开始

- 第一次使用，从[快速开始](guide/02-getting-started.md)创建并查询博客，再[接入 EF Core、幂等和命令锁](guide/blog-persistence.md)。
- 开发业务功能，从 [2.0 使用指南](../../v2/README.md)运行领用、商品 API 和交易示例，按实际源码查找调用方式。
- 阅读整体边界和充值事务，参见 [NexDDD-2.0-总体架构设计](docs/NexDDD-2.0-总体架构设计.md)。
- 组织解决方案和包依赖，参见 [NexDDD-2.0-项目及模块目录规范](docs/NexDDD-2.0-项目及模块目录规范.md)。
- 评审开发者调用方式，参见 [NexDDD-2.0-核心API设计](docs/NexDDD-2.0-核心API设计.md)。
- 规划 1.x 迁移和回退，参见 [NexDDD-1.x-to-2.0-重构迁移方案](docs/NexDDD-1.x-to-2.0-重构迁移方案.md)。
- 从 M1-01 开始拆分开发，参见 [NexDDD-2.0-分阶段开发任务清单](docs/NexDDD-2.0-分阶段开发任务清单.md)。
- 核对首版范围及业务结果，参见 [NexDDD-首版范围评审](docs/NexDDD-首版范围评审.md)。

## 可直接用于跟踪的表格

- [决策与任务对照](docs/Q1-Q133-决策与任务对照.csv)给每一项决定指定主任务。跨阶段能力仍须结合其余任务验收。
- [开发任务跟踪](docs/M1-M5-开发任务跟踪.csv)保留前置依赖、完成标准、状态、负责人和证据位置。
- [验收记录](docs/T01-T14-验收记录.csv)保留前 14 条原始定义，后续各行列出实测环境、提交号和结果。

## 历史决策

[统一用语](CONTEXT.md)解释框架概念。前十四轮按原文保留，旧记录中的待定事项以之后明确该问题的决策为准。目录、C# 签名、分支名及任务编号属于本次设计建议。

| 决策编号 | 架构记录 |
|---|---|
| Q1–Q5 | [0001 · NexDDD 核心独立于第三方组件，基础设施通过 Provider 扩展](docs/adr/0001-core-dependencies.md) |
| Q6–Q12 | [0002 · 一个核心包按模块组织，外部实现通过统一 Builder 组合](docs/adr/0002-core-modules-and-providers.md) |
| Q13–Q20 | [0003 · 领域模型按接口接入，应用层创建实体时传入标识](docs/adr/0003-domain-model.md) |
| Q21–Q29 | [0004 · 命令与查询独立分发，管线按注册顺序执行，EF 保存顺序见 0016](docs/adr/0004-dispatch-and-pipelines.md) |
| Q30–Q39 | [0005 · 保留完整通用仓储，按能力扩展 EF Core，统一显式更新与工作单元边界](docs/adr/0005-repositories-and-unit-of-work.md) |
| Q40–Q47 | [0006 · 默认仓储、查询复用与工作单元保存规则](docs/adr/0006-repository-behaviors.md) |
| Q48–Q57 | [0007 · 命令幂等、乐观并发与分布式锁独立组合](docs/adr/0007-idempotency-concurrency-and-locks.md) |
| Q58–Q67 | [0008 · 幂等超时恢复、丢锁处理与并发版本管理](docs/adr/0008-idempotency-recovery-and-versioning.md) |
| Q68–Q77 | [0009 · 集成事件显式发布，可靠投递由 Provider 实现](docs/adr/0009-integration-events-and-delivery.md) |
| Q78–Q87 | [0010 · 消息信封、事务登记、消费管线与失败恢复](docs/adr/0010-message-contracts-and-consumption.md) |
| Q88–Q97 | [0011 · 可选多租户、统一上下文与可扩展的数据权限](docs/adr/0011-multi-tenancy-and-data-access.md) |
| Q98–Q107 | [0012 · 操作主体、租户作用域与数据写入保护](docs/adr/0012-actors-tenant-scopes-and-write-guards.md) |
| Q108–Q117 | [0013 · 认证授权、分层审计与可替换的错误响应](docs/adr/0013-authorization-auditing-and-errors.md) |
| Q118–Q127 | [0014 · 输入验证、缓存、标识、时间与基础诊断](docs/adr/0014-application-services-and-diagnostics.md) |
| Q128–Q133 | [0015 · NexDDD 2.0 版本、示例与交付边界](docs/adr/0015-version-and-delivery.md) |
| M11 · 更新 Q26、Q27、Q45 | [0016 · EF 先写入再分发，共享事务由外层提交](docs/adr/0016-domain-event-commands.md) |
