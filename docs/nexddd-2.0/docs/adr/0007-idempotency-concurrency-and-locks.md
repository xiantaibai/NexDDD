---
status: accepted
---

# 命令幂等、乐观并发与分布式锁独立组合

2026-12-15 · 第七轮 Q48–Q57

同一笔充值的两次回调需要防止重复入账。两笔独立充值写入同一账户时，需要防止余额相互覆盖。两个服务实例争用同一个结算任务时，需要协调执行权。NexDDD 分别提供幂等、乐观并发和锁三种能力，项目按业务需要组合使用。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q48 · B | 幂等规则与命令锁规则分别由独立的命令策略类提供，命令本身只承载业务参数。 |
| Q49 · B | 框架统一组织租户范围、稳定的操作标识和业务唯一键。业务负责提供同一笔操作在重试时保持不变的业务键。 |
| Q50 · C | 已完成的重复请求默认报告已完成异常，业务可提供自定义响应。框架不强制保存整份返回值，也不再次运行命令处理器。 |
| Q51 · A | 已有相同请求正在处理时立即报告处理中异常。处理中和已完成使用可区分的错误码，调用方决定是否稍后重试。 |
| Q52 · C | 可选的业务参数指纹由业务指定关键字段。开启后，同键但关键参数不同的请求按冲突处理，不能沿用原请求的成功响应。 |
| Q53 · B | 提供数据库和 Redis 两种幂等实现，允许扩展其他 Provider。两者须说明各自的事务保障与去重范围。 |
| Q54 · B | 已发起事务提交但结果未知时，保留可供核实的记录。确认回滚后才可释放本次处理占用。不能因捕获异常直接删除记录并放行。 |
| Q55 · B | 仅最外层命令执行命令幂等和命令锁策略。嵌套命令共享外层工作单元，不独立占用幂等键、获取命令锁或标记完成。 |
| Q56 · B | 领域模型通过可选接口声明乐观并发能力。无需给所有聚合根增加版本字段。 |
| Q57 · B | Core 保留独立的分布式锁抽象，命令锁复用该抽象。后台作业等非命令场景可单独申请锁，具体实现由 Provider 接入。 |

## 用同一账户区分三个标识

假设租户 T1 通过渠道 P 的商户 M 为账户 A 充值。示例中的分隔符仅便于阅读，键的实际编码方式尚未确定。

| 含义 | 示例 | 约束 |
|---|---|---|
| 幂等键 | T1 / Recharge / P / M / PAY001 | 如流水号只在渠道和商户内唯一，业务键也要包含这两项。重复回调沿用原键。 |
| 可选参数指纹的输入 | 账户 A、10000 分、人民币 | 同一交易号改成其他账户或金额应报告冲突。投递时间、跟踪标识等每次都会变化的字段不宜参与。 |
| 命令锁的资源键 | T1 / Account / A | PAY001 与 PAY002 是两笔独立交易。需要按账户互斥时，两笔交易可共用此资源键。 |

服务端每次执行使用的请求标识可以变化。该标识用于区分处理者，不能替代跨重试稳定的业务键。账户的并发版本描述读取时的数据状态，也不能代替支付流水号。

## 状态与事务边界

- **同键重复。** 启用了指纹时先判断业务意图是否一致。指纹一致且正在处理时立即报告处理中。已完成时由策略决定是否返回业务成功响应。重复请求不应再次触发入账或领域事件。
- **外层完成。** 提前保存、内层命令返回和最外层事务成功提交代表不同阶段。提前保存后内层失败，仍按 Q46 回滚，不能向重试方报告充值成功。
- **提交结果未知。** 提交时断线可能发生在数据库提交之前或之后。应先依据可信的事务记录或业务流水核实。已确认成功则沿用完成结果，已确认回滚才可放行重试，证据不足时保持待核实。处理时长超限本身不能证明事务已回滚。
- **存储能力。** 数据库实现可将完成标记与业务写入放进同一本地事务。Redis 单独写入无法与业务数据库形成同一本地事务。资金类业务建议用业务流水唯一约束兜底，保留独立核实途径。具体适配流程尚待确认。
- **锁的范围。** 锁只在有效持有期间协调访问，无法证明某笔业务此前是否已经执行。对关键资源还要由持久化层防止过期执行者覆盖后续写入。

## 与当前源码的差异

以下为对提交 bc18d6c 的静态核对，供实现时使用。

| 源码 | 需要关注的行为 |
|---|---|
| [幂等管线](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Idempotency/Providers/IdempotentBehavior.cs#L26-L84)及[异常定义](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Idempotency/IdempotencyException.cs#L17-L22) | 已有独立策略。已完成和处理中共用重复提交错误码，执行异常时直接尝试删除记录。 |
| [数据库幂等存储](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Idempotency/DbIdempotencyStore.cs#L88-L188) | 超时接管会更新处理者标识。写完成标记时未核对影响行数，删除记录也未限定为处理中。旧处理者可能在失去资格后继续提交。 |
| [幂等配置](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Idempotency/IdempotencyOptions.cs#L18-L52)及 [Redis 完成逻辑](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.DistributedLocks.Redis/RedisIdempotencyStore.cs#L153-L198) | 默认过期时长为 1 分钟，已完成清理任务间隔为 7 天。Redis 完成时沿用剩余有效期，数据库完成时也未重置过期时间。清理间隔无法代表成功后的去重时长。 |
| [工作单元管线](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Behaviors/CommandUnitOfWorkBehavior.cs#L60-L112) | 当前在业务提交前调用幂等完成操作。若完成标记位于独立的 Redis 存储，可能在数据库回滚前就对外可见。 |
| [锁接口](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/DistributedLocks/IDistributedLock.cs#L6-L24)、[锁句柄](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/DistributedLocks/ILockSynchronizationHandler.cs#L6-L8)与[命令锁管线](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/CommandLocks/Providers/CommandLockBehavior.cs#L33-L84) | 已有独立锁抽象和丢锁信号。当前命令锁管线负责获取与释放，未消费丢锁信号。 |

## 建议验收场景

1. 同一充值请求并发到达两次。首次仍在执行时，第二次能区分处理中状态。首次成功后再次调用，自定义响应可返回成功，余额和流水只变更一次。
2. 启用指纹后，使用相同流水号更换金额或账户，验证请求被拒绝。换到另一个租户使用相同流水号时，两个租户互不干扰。
3. 在数据库提交成功但客户端未收到确认时模拟断线。重试不得重新入账。再覆盖确定回滚的路径，确认能够安全重试。
4. 两笔不同流水号同时向同一账户充值 100 元与 50 元。若发生冲突，调用方必须获知。两笔均确认成功后，余额应净增 150 元。
5. 嵌套命令执行失败，外层捕获异常后请求完成。工作单元拒绝提交，既不重复加锁，也不保留错误的已完成结果。
6. 分别对数据库与 Redis 实现测试业务提交前后中断的情形，记录各自的恢复行为，防止把独立存储的暂时状态当作最终入账证据。

以上场景尚未执行。后续还需确认超时接管与保留期限、Provider 完成时机、丢锁处理、版本字段、批量写入与并发冲突的具体规则。

## 参考

- [EF Core 提交失败与事务结果核实](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency)
- [EF Core 并发令牌](https://learn.microsoft.com/en-us/ef/core/saving/concurrency)与[集合更新的并发检查](https://learn.microsoft.com/en-us/ef/core/saving/execute-insert-update-delete)
- [ABP 并发检查](https://abp.io/docs/latest/framework/infrastructure/concurrency-check)
- [Redis 分布式锁的有效期与释放](https://redis.io/docs/latest/develop/clients/patterns/distributed-locks/)
