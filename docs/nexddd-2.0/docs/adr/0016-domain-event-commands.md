---
status: accepted
---

# ADR 0016 · EF Core 在同一事务中先保存再分发，外层统一提交

依据最新事务要求，以 [master 的命令行为](https://github.com/xiantaibai/NexDDD/blob/bc18d6c2b1f660c941e9cb9b0566a51efb72ffb7/src/NexDDD.Provider.EntityFrameworkCore/Behaviors/CommandUnitOfWorkBehavior.cs#L41-L78) 与 [SaveEntitiesAsync](https://github.com/xiantaibai/NexDDD/blob/bc18d6c2b1f660c941e9cb9b0566a51efb72ffb7/src/NexDDD.Provider.EntityFrameworkCore/AppDbContextBase.cs#L115-L145) 为准。取代之前提交后逐条开事务的讨论稿。对 EF Provider 更新 ADR 0004 的 Q26、Q27 和 ADR 0006 的 Q45。保留 Q28、Q36–38、Q46、Q54–55、Q68、Q72、Q76 的约束和结论。

## 事务约定

1. 开启 EF 事务的命令或显式工作单元拥有提交权。先写入待保存的数据库变更，然后顺序分发本批领域事件。当前事务内的普通数据库查询能看见已写入的数据。保存不等于提交。
2. 同作用域的普通嵌套命令和事件中调用的命令都复用当前 DbContext 和数据库事务。内层返回前写入并处理它产生的事件，然后继续外层尚未处理的事件。支持同步等待真实的业务结果，不另开 Scope，不自动延迟命令。
3. 顺序处理事件回调中新增的跟踪变更和后续事件，防止遗漏 Trading 的本地流水。保存前登记即将删除的事件来源，以便 EF 分离实体后仍能分发。只有最外层完成时处理关键参与者、幂等完成与事务发件箱，并最终提交一次。显式提前保存仍然不能提交。
4. 保留 2.0 的加强保护。内层失败、拒绝、取消或写入失败使整个工作单元失去提交资格，外层捕获后仍不能部分提交。提交确认丢失进入待核实状态。禁止订阅者直接重入保存。纯内存应用仍在外层命令结束时排空队列，不要求数据库。其他 Provider 的既有行为不自动改变。

## 检测和代价

共享事务可能延长锁持有时间。统一资源访问顺序，事件里避免跨模块反向取锁、网络调用、并发共用 DbContext 或同步等待独立事务。模块依赖只指向契约。要求独立回滚或持久重投的动作沿用 PublishAsync 和事务 Outbox，提交后由独立消费者处理。

通过 Builder 配置领域事件内发命令的检测。Off 允许且不告警，Warn 默认允许并记录风险，Throw 在子命令管线前拒绝并否决事务。处理器追踪可单独开启。记录命令、事件和订阅者类型，不记录载荷。命令和事件递归深度、事件数量上限及回滚保护始终生效。它们限制应用调用链，不能检测数据库引擎的全部死锁。配置见[接入指南](../../guide/persistence.md)，验证见 [M11 任务单](../../../development/NexDDD-M11-Codex任务单.md)和[锁顺序实验](../../../development/M11-acceptance.md)。
