---
status: accepted
---

# 集成事件显式发布，可靠投递由 Provider 实现

2026-12-15 · 第九轮 Q68–Q77

一笔充值会在账户服务中产生余额与流水变更。设备、通知、报表等服务需要分别处理这笔充值。NexDDD 统一事件契约、发布方式和消费边界，具体消息组件负责持久化投递。只使用本地领域事件的应用无需引入 CAP、消息队列或跨服务投递设施。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q68 · C | 应用层命令处理器和领域事件处理器均可显式发布集成事件。框架不自动把所有领域事件广播到外部。 |
| Q69 · B | 业务事件实现 IIntegrationEvent 标记接口，无须继承统一基类。 |
| Q70 · B | 框架用统一消息信封组织业务内容及公共信息，Provider 可将公共信息映射到消息头。 |
| Q71 · C | 通过特性显式声明稳定的事件名称与版本。重构 C# 类名或命名空间时保持对外契约稳定。 |
| Q72 · B | Core 提供可靠发布契约。CAP 等 Provider 实现事务发件箱、持久化投递和失败恢复。首版不在 Core 内另建一套消息表及投递调度器。 |
| Q73 · B | 默认采用可靠发布，另有显式的即时发布入口。调用者选择即时发布时接受消息可能先于业务提交对外可见的后果。 |
| Q74 · C | 启动时检查已声明的能力，运行时检查实际事务能否满足所请求的发布保障。无法满足时明确失败，禁止静默降级。 |
| Q75 · C | 支持多个独立消费组。每个组对同一事件契约只有一个逻辑处理入口，组内允许多个实例竞争消费。重复注册冲突在启动时报告。 |
| Q76 · B | 消费默认开启工作单元，允许显式关闭。开启时，内部命令共享消费工作单元，成功提交后才向 Provider 报告消费成功。 |
| Q77 · B | 消费幂等按需启用，复用已有幂等基础设施。消息消费使用独立策略，避免同一消息在一个组的处理结果影响其他组。 |

## 一笔充值的完整边界

| 阶段 | 发生的事实 | 故障时应验证的结果 |
|---|---|---|
| 账户服务修改余额 | 领域事件处理器补充本地流水，命令处理器或领域事件处理器中的一个负责发布到账事实。 | 同一业务事实应明确由谁发布，避免两个入口各发一次。 |
| 可靠发布登记 | 事务适配让待发消息与余额、流水加入同一本地事务。 | 提前保存后外层失败，余额、流水与待发记录一起回滚。 |
| 账户服务提交 | 余额和待发记录已持久化。此时只确认发布方完成了自己的本地工作。 | 提交后、发往消息队列之前进程停止，Provider 恢复后仍可依据记录继续投递。 |
| 设备服务消费 | 消费处理器在自己的工作单元内生成设备侧待执行指令。通知、报表组独立执行。 | 设备服务写入失败不能被当作消费成功。已经成功的其他组无需一同回滚。 |
| 设备服务提交后重投 | 若已启用消费幂等，应能识别上次已成功的处理。 | 设备服务提交后、报告成功之前进程停止。再次收到消息时，不重复生成同一业务指令。 |

设备服务持久化了待执行指令，只能证明指令进入待执行流程。设备是否收到指令、是否已经完成充值，需要由设备业务和协议自行确认。框架不承诺外部设备恰好执行一次。

## 与既有架构决策的衔接

- **Core 与 Provider。** 沿用 Q1、Q6–Q12。事件契约、信封及发布和消费扩展点位于 NexDDD.Core 的集成事件模块。普通 CAP 接入和 EF Core 事务适配按需组合。只消费消息的应用不应因引用消息适配而被迫引入 NexDDD 的 EF Core 实现。
- **领域事件与集成事件。** 沿用 Q27、Q45。本地领域事件在每次工作单元保存前顺序处理。期间可以登记对外事件。可靠发布的登记应参与本次业务事务，提前保存不允许下游提前观察到成功结果。
- **即时发布。** 即时发布可能产生无法由本地事务撤回的外部效果。调用方应明确选择并评估这一点。可靠发布配置缺失时不得改走即时路径。
- **消费与提交。** 沿用 Q46、Q54。消费工作单元内的嵌套命令失败后，即使消费处理器捕获了异常，工作单元仍只能回滚。提交结果未知时需要核实，不能因处理器正常返回就报告成功。
- **消费幂等。** 可复用 Q58–Q61 的占位、完成和恢复机制。若要求消费结果与数据库去重记录原子生效，二者应共享消费方的本地事务。独立缓存的完成标记不能单独证明业务已提交。
- **事件版本与并发版本。** Q71 的事件版本识别消息契约。Q64 的 Version 识别某一行数据的并发状态。两者变化的时机不同，不能相互代替。

## 现有实现与差距

以下依据 NexDDD 提交 bc18d6c 及项目指定的 CAP 8.2.0 静态核对。目标行为尚未写入代码。

| 位置 | 现状与影响 |
|---|---|
| [事件发布器](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Cap/CapIntegrationEventPublisher.cs#L19-L32)与[订阅注册](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Integration/IntegrationExtensions.cs#L23-L42) | 发布和订阅名称由类型派生。扫描只取第一个处理接口，订阅表按事件名赋值，后注册者可能覆盖前者。需要按显式契约和消费组建立唯一映射。 |
| [CAP 项目引用](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Cap/NexDDD.Provider.Cap.csproj#L11-L18)与 [UseCap](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Cap/CapServiceExtensions.cs#L17-L25) | 普通 CAP 包直接引用 EF Core Provider。注册发布与消费服务不能证明当前业务事务已与 CAP 绑定。 |
| [MySQL 事务适配](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Cap.Mysql/CapMySqlPublisherTransactionHandler.cs#L12-L23)与 [CAP 事务发布分支](https://github.com/dotnetcore/CAP/blob/v8.2.0/src/DotNetCore.CAP/Internal/ICapPublisher.Default.cs#L159-L185) | 可复用现有事务接入点。CAP 发布器按实际事务决定是否独立保存消息。PostgreSQL、人大金仓等组合仍需各自验证。 |
| [消费调用器](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Cap/CapIIntegrationSubscribeInvoker.cs#L118-L162)与 [CAP 消费执行器](https://github.com/dotnetcore/CAP/blob/v8.2.0/src/DotNetCore.CAP/Internal/ISubscribeExector.Default.cs#L86-L120) | 调用过滤器将异常标记为已处理后可能正常返回。另在 [CAP 调用阶段](https://github.com/dotnetcore/CAP/blob/v8.2.0/src/DotNetCore.CAP/Internal/ISubscribeExector.Default.cs#L175-L211)，OperationCanceledException 会被捕获并忽略，外层可能继续记录成功。应验证未提交的取消处理不会被误报成功。 |

## 建议验收场景

1. 仅启用本地事件的项目可在没有 CAP 的情况下启动。本地处理器新增流水后能在同一次正常保存中持久化。
2. 业务类型改名，事件的显式名称与契约版本不变，独立部署的旧消费者仍能收到兼容消息。一个类型实现多个接口时，逐项验证订阅登记。
3. 同一契约为设备、通知和报表注册三个组，分别收到消息。组内两个实例竞争处理。同组重复注册两个逻辑入口时，启动失败并指出冲突来源。
4. 声明可靠事务发布却缺少匹配的事务适配，初始化或实际发布时给出可定位的错误。回滚后没有可对外投递的记录。
5. 业务提交后暂停发送进程，再恢复投递。消费方模拟事务已提交但成功反馈丢失。开启消费幂等后，即使重新投递，仍只产生一条有效设备指令。
6. 消费者分别模拟处理器异常、提交前取消、嵌套失败被捕获和提交确认丢失。核对业务表、去重记录与 Provider 状态，不得用正常返回掩盖未完成的消费。
7. 显式选择即时发布后让外层事务回滚。验证提供给开发者的说明与实际投递边界一致。

以上均为待执行的验收场景。信封必填字段、消息标识与重放规则、无工作单元时的可靠发布、消费重试边界与失败恢复仍待确认。

## 参考

- [CAP 官方项目说明](https://github.com/dotnetcore/CAP)与[消费幂等说明](https://cap.dotnetcore.xyz/user-guide/en/cap/idempotence/)。
- [ABP 分布式事件总线与 Outbox、Inbox](https://abp.io/docs/latest/framework/infrastructure/event-bus/distributed)。
