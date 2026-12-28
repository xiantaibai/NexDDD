# NexDDD.Core 2.0 预览

面向 .NET 10。领域模型只使用 BCL，其余模块引用官方依赖注入与日志抽象。注册入口为 services.AddNexDDD()。按需启用验证、授权、租户、幂等、资源锁、工作单元、消息与诊断。Guid 使用默认生成器，long 由应用传入或显式配置生成器。

持久化使用独立的 NexDDD.Provider.EntityFrameworkCore。NexDDD.Provider.Cap 负责消息投递，PostgreSQL 业务事务登记须配套 NexDDD.Provider.Cap.PostgreSql。Redis、Web 和 OpenTelemetry 均按需安装。请根据仓库的数据库矩阵和验收记录核对可用组合。本地预览不代表已完成生产验收。

## 源码学习顺序

先从领域对象与公开接口理解职责，再沿一次命令追踪内部实现。类型摘要解释协作边界，方法文档解释输入、结果及失败条件，关键实现处的行注释解释执行顺序的原因。

| 顺序 | 目录及入口 | 阅读重点 |
|---|---|---|
| 1 | `Domain/Entity.cs`、`AggregateRoot.cs`、`ValueObject.cs` | 标识由应用提前分配；聚合暂存事件；值对象按同类型成员序列比较，复制是浅拷贝。 |
| 2 | `DependencyInjection/NexDddBuilder.cs`、`DispatchExtensions.cs` | 统一 Builder 如何登记显式处理器、限定扫描范围及管线顺序。 |
| 3 | `Dispatching/Dispatcher.cs`、`Pipeline.cs`、`CommandExecution.cs` | 定位强类型委托，按内置顺序和自定义行为相对顺序执行，隔离嵌套与并发写入。 |
| 4 | `Authorization/Permissions.cs`、`Context/Contracts.cs`、`OperationContext.cs`、`TenantManager.cs` | 授权先于业务与历史回执，异步上下文负责进入、恢复和锁定租户范围。 |
| 5 | `Validation/InputValidation.cs`、`DomainEvents/DomainEventQueue.cs` | 验证器顺序等待；递归路径去环；事件分批移交及后续事件排空。 |
| 6 | `UnitOfWork/Contracts.cs`、`UnitOfWorkBehavior.cs` | 提前保存、最终提交、仅可回滚与提交结果未知分别意味着什么；持久化实现在独立 Provider 中。 |
| 7 | `Idempotency/Contracts.cs`、`IdempotencyBehavior.cs`、`Locking/Locks.cs` | 业务键防重与资源锁互斥的区别；执行者所有权、同事务完成、独立标记与失锁处理。 |
| 8 | `Repositories/Repositories.cs`、`Queries.cs`、`Bulk.cs` | 普通聚合写入等待工作单元；集合写入立即执行且不自动产生事件；查询保留可翻译的表达式树。 |
| 9 | `Integration/Publishing.cs`、`ConsumptionContracts.cs`、`ConsumptionExtensions.cs`、`Consumption.cs` | 从订阅配置读到消费授权、分组去重和事务确认。返回消息标识时，下游可能仍在处理。 |
| 10 | `Auditing/Operations.cs`、`Diagnostics/NexDiagnostics.cs` | 普通审计失败如何隔离，内层返回为何记作待提交，诊断如何区分成功、失败和未知。 |

一次典型写入的阅读路径为：调度入口 → 授权 → 验证 → 幂等资格 → 资源锁 → 工作单元 → 业务处理器 → EF 写入 → 领域事件及派生写入 → 最终参与者登记与保存 → 提交。具体启用哪些行为由宿主注册决定。消息消费创建的外层工作单元可以包裹内部命令；内层返回并不表示整体提交。

## 注释检查

在仓库根目录执行 `dotnet test v2/tests/NexDDD.Architecture.Tests --filter FullyQualifiedName~CommentCoverageTests`，可核对全部手写类型、方法、构造函数、属性、枚举成员以及参数和返回值的中文说明。主构造参数记录在类型文档中，局部函数使用中文行注释。自动属性访问器通过属性文档解释；匿名委托在所属方法及关键步骤中说明。编译器生成成员与构建产物不要求手工注释。

完整验证入口仍是 `bash v2/eng/verify.sh`。Core 已启用公开成员缺失 XML 文档的编译检查。语法检查只能保证注释存在且包含中文，职责是否准确、是否便于学习仍须结合源码评审。
