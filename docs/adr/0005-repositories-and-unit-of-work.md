---
status: accepted
---

# 保留完整通用仓储，按能力扩展 EF Core，统一显式更新与工作单元边界

2026-12-15 · 第五轮 Q30–Q39

NexDDD 需要让开发人员复用常见查询，减少不同聚合根上相同的接口、实现和测试代码。框架保留完整的通用仓储，继续完善 EF Core 的开发体验。核心契约与具体 ORM 解耦，其他 Provider 可以按其能力接入。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q30 · B | 核心契约独立于 ORM，框架团队重点维护 EF Core Provider，允许业务团队自行接入其他 ORM。 |
| Q31 · A | 保留现有完整通用仓储的能力，补充能减少重复工作的常用方法。普通查询无需每个聚合根单独编写一组仓储方法。 |
| Q32 · C | 聚合仓储负责加载与写入，通用查询仓储承接常规读取，专用查询处理复杂投影、跨表读取和报表。 |
| Q33 · C | IQueryable 查询是一项可选能力。支持 LINQ 的 Provider 可以提供查询入口，其他 Provider 无须模拟 LINQ 翻译。 |
| Q34 · C | 领域模型和命令处理逻辑与 EF Core 解耦。查询处理器允许按需使用 EF Core。若两者在同一项目中，需要通过代码规则保障依赖方向。 |
| Q35 · A | 业务修改已有聚合后显式调用 Update。仓储操作与最终保存、事务提交分开。 |
| Q36 · B | 命令默认由管线管理工作单元，后台作业等特殊入口也可以显式开启、完成并释放工作单元。 |
| Q37 · B | 允许在当前显式事务中主动提前保存，事务仍由最外层工作单元最终提交。内层命令返回时不自动保存。 |
| Q38 · D | 首版一个工作单元使用一个写入上下文。保留扩展空间，多个库或上下文的联合提交不在首版承诺内。 |
| Q39 · B | 批量操作通过独立接口提供，单独约定执行时机、隔离、审计与事件行为。 |

## 取舍与影响

- **调用方便与扩展成本。** Q31 要求完整、可复用的开发体验，Q33 允许不同 Provider 声明不同的能力。仓储接口、共享实现和扩展方法如何分工，留待下一轮确认。
- **显式更新与 EF 跟踪。** 当前写仓储默认跟踪实体，且 Update 直接调用 DbContext.Update。EF 可以自动保存已跟踪对象的变化。对脱离跟踪的对象图直接执行 Update 又可能扩大更新范围。Q35 已确定调用约定，遗漏调用时的强制策略尚未确定。
- **保存与提交。** Q27 的常规流程继续采用保存前分发。Q37 增加的是主动提前保存入口。应明确它与待分发事件的执行顺序、失败处理和重复分发保护。提前保存只有在显式事务内才有“仍可整体回滚”的保障。
- **既有 API 的迁移。** 第五轮没有要求删除现有方法或一律保留原签名。涉及返回类型、条件组合和删除行为的改变应明确记录，避免旧项目升级后查询结果悄然改变。

## 当前源码与可复用方向

以下内容是设计依据与候选做法，尚未写入框架。

| 现状 | 建议 |
|---|---|
| [仓储扫描](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Extensions/ServiceCollectionExtensions.cs#L46-L105)已能为 Entity 子类注册默认查询仓储，写侧扫描具体仓储实现 | 延用自动注册机制，识别接口式实体和聚合根。常规业务可直接注入泛型仓储，特殊业务单独扩展。 |
| [多条件 Where](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/LinqBuilder/Extensions/IEnumerableExtensions.cs#L43-L97)的注释指向“与”，实现使用 Or | 提供语义清晰的 WhereIf、WhereAll、WhereAny。旧重载先补测试、标记迁移方式，再决定是否废弃。 |
| [当前分页和排序](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Extensions/DbContextExtensions.cs#L66-L124)每次统计总数，排序字段不存在时跳过 | 为后台表格提供带总数的分页，为日志和抄表历史提供不计总数的下一页。使用允许的排序字段及唯一的次级排序键，传递取消令牌。 |
| [商品查询模板](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/templates/NexDDD.Ddd.Template/content/src/Company.Project.Application/Products/GetProductQueryHandler.cs#L27-L41)已直接投影 DTO | 保留简单 LINQ 写法。将重复的业务筛选条件提取一次，让列表、统计和导出分别选择所需字段。 |
| [写仓储](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/NexRepositoryBase.cs#L33-L49)对更新实体直接调用 DbContext.Update | 对已跟踪聚合优先保留属性级变化检测。对外部传入的对象图单独定义更新范围，避免将未提供的字段写回。 |

## 参考做法

- [ABP 默认仓储](https://abp.io/docs/latest/framework/data/entity-framework-core)与[仓储接口](https://abp.io/docs/latest/framework/architecture/domain-driven-design/repositories)展示了默认泛型仓储、自定义仓储和基础读取能力的分工。
- [Furion 仓储模式](https://furion.net/docs/dbcontext-repository/)通过泛型实体、只读、只写、SQL 及扩展仓储提供不同的使用入口。
- [Ardalis.Specification](https://specification.ardalis.com/features/withprojectionof.html)展示了在共享筛选与排序逻辑的基础上应用不同投影的方式。这里借鉴其设计思路，无须新增依赖。
- [微软 .NET DDD 持久化设计](https://learn.microsoft.com/en-us/dotnet/architecture/microservices/microservice-ddd-cqrs-patterns/infrastructure-persistence-layer-design)说明聚合写入与独立查询的分工。
- [EF Core 跟踪](https://learn.microsoft.com/en-us/ef/core/querying/tracking)、[显式跟踪](https://learn.microsoft.com/en-us/ef/core/change-tracking/explicit-tracking)、[分页](https://learn.microsoft.com/en-us/ef/core/querying/pagination)和[事务](https://learn.microsoft.com/en-us/ef/core/saving/transactions)用于核对上述实现约束。

## 建议验收场景

1. 新增两种聚合后，按主键获取、批量查 ID、条件计数、投影分页均能复用通用方法，业务人员无须编写重复的查询实现。
2. 充值列表、导出、汇总使用同一套组织、状态和时间条件。对照固定数据，三个入口选中的业务范围一致，分页只影响列表。
3. 不提供 IQueryable 的适配器能独立接入其支持的基础契约，缺少所需能力时给出明确诊断。
4. 修改一个已加载聚合的单个属性并显式 Update，未修改的业务字段和关联对象不应被无意覆盖。
5. 提前保存订单后，后续流水写入失败，整个事务回滚。正常完成时，每个本地领域事件在单次成功执行中只处理一次。
6. 同一工作单元尝试接入第二个写上下文时给出清晰错误。批量操作在隔离数据上验证租户范围和事务回滚。

以上验收项目尚未执行。
