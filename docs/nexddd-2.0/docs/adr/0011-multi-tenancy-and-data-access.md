---
status: accepted
---

# 可选多租户、统一上下文与可扩展的数据权限

2026-12-15 · 第十一轮 Q88–Q97

NexDDD 面向单体应用、共享数据库的 SaaS、使用独立数据库的客户及私有化部署。多租户模块需要提供一致的隔离边界，同时允许各业务系统自行定义组织层级和数据权限。没有多租户需求的项目可以保持简单。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q88 · B | 多租户模块放在 NexDDD.Core 内，由应用通过统一 Builder 显式启用。未启用的项目无须配置租户。 |
| Q89 · B | 首版支持共享数据库按租户隔离、每租户独立数据库，两种模式可以在同一应用中混用。每个工作单元仍只使用一个写入数据库。首版不承诺独立 Schema。 |
| Q90 · A | 租户标识 TenantId 统一为 long，贯穿租户上下文、持久化及跨模块契约。Q16 对普通实体主键的泛型约定继续有效。 |
| Q91 · C | 首版严格隔离租户专属数据。平台和公共数据由业务显式建模并授权，不自动向租户查询混入公共记录。 |
| Q92 · C | 启用多租户后，区分未解析、平台、具体租户三种状态。平台操作需要明确授权。未解析状态禁止访问租户数据。 |
| Q93 · C | 提供独立的当前用户、当前租户和追踪上下文读取接口，并提供统一的只读访问入口。 |
| Q94 · B | 框架只定义基础身份信息与扩展入口。组织、部门、岗位等属性由业务扩展。用户 ID 的具体类型另行确定。 |
| Q95 · C | 支持多个租户解析策略。候选租户必须结合可信身份、成员关系或服务授权进行统一校验。非 HTTP 入口同样需要建立有效范围。 |
| Q96 · B | 提供统一、可扩展的数据过滤机制，内置租户隔离和软删除。租户范围受额外授权保护。新增、更新、删除和批量操作均须维护租户归属。 |
| Q97 · B | Core 提供数据权限契约及应用入口。业务决定具体规则，覆盖查询、统计、导出和受限写入。首版不在 Core 内固化组织树、角色模型或固定数据范围枚举。 |

## 同一套框架的部署方式

| 场景 | 访问边界 |
|---|---|
| 无租户需求的内部应用 | 可不启用多租户模块。项目仍可配置认证、功能权限和部门数据范围。 |
| 共库租户 A、B | 两个租户共用数据库。每次操作都以经过授权的租户限定数据范围。 |
| 独库租户 C | 业务在目标租户的数据库上执行。选择数据库前同样需要确认租户和授权。 |
| 私有化单客户部署 | 如果复用带租户标记的 SaaS 模型，可显式配置固定租户解析策略。客户未携带租户字段不代表平台权限。 |
| 多组织租户 | 先确认租户，再应用业务定义的组织与操作范围。不同组织可共用一个租户。 |

固定租户是显式配置的部署方式。多租户模块已启用但解析失败时，不能自动切换到固定租户、默认数据库或平台权限。

## 租户上下文与身份

| 状态 | 含义 | 约束 |
|---|---|---|
| Unresolved | 尚未建立有效的租户或平台范围 | 禁止访问租户业务数据。可按宿主明确配置处理登录、租户选择等不依赖租户业务数据的流程。 |
| Host | 已验证的平台操作范围 | 仅允许获准的平台操作。跨租户读取或代租户执行需另有明确授权。 |
| Tenant | 已验证的具体租户 | 受当前租户、功能权限和适用的数据范围共同约束。 |

接口名称可沿用 ICurrentUser、ICurrentTenant、ICurrentTrace 和 ICurrentContext。统一入口只组合本次操作所需的上下文信息。用户标识类型、服务身份的表达和作用域切换 API 仍需确认。

HTTP 请求、后台任务和集成事件都可能触发同一业务逻辑。结合 Q85，消费方需要在创建依赖租户的处理器、仓储或数据库上下文之前验证租户。消息、请求头及路由中的租户值只表达目标范围。应由服务端核实当前身份能否进入该范围。

## 以长沙分公司退款为例

员工持有运营商 A 的退款权限，业务规则限制其只能处理长沙分公司的订单。运营商 B 与 A 共库，运营商 C 使用独立数据库。

| 操作 | 应有行为 |
|---|---|
| 查询待退款订单、统计金额、导出明细 | 三个入口应用相同的租户与组织规则。汇总金额不应包含明细无法访问的订单。 |
| 申请查看已软删除订单 | 获准后可以调整软删除过滤，租户和组织范围仍然有效。 |
| 传入其他租户的订单主键更新或删除 | 数据库中的原记录保持不变。仅给传入对象填写当前租户标识无法证明该记录属于当前租户。 |
| 批量修改包含越界记录的集合 | 任何越界记录都不得被修改。显式 ID 集合是否整批拒绝、是否返回部分处理结果另行确认。 |
| 获准代租户 C 执行业务 | 在确认目标租户与授权后使用 C 的数据范围。不能把前一个租户的连接、跟踪实体或待提交变更带到 C。 |

一种便于评审的表达是，查询可见范围由租户范围、当前操作的数据权限、软删除可见性与业务查询条件共同限定。修改和删除还需要验证对目标记录的写权限。查询权限不能自动推导出修改权限。

## 与既有决策的衔接

- **领域模型。** Q15 通过可选能力接口标记租户专属实体。公共模型和租户模型的访问策略分开考虑。未标记模型不会自动获得面向所有人的公开权限。
- **工作单元。** Q38 只允许一个写入上下文。共库与独库并存并未扩展单个工作单元的事务保证。跨库汇总应单独设计。
- **查询与写入。** Q33、Q34 允许可选 IQueryable 与直接使用 EF Core 的查询路径。框架应逐一说明通用仓储、专用查询、直接 ORM、原生 SQL 的保障范围，不能把普通仓储提供的过滤视作所有入口都已自动隔离。
- **并发与批量。** Q64–Q67 的版本条件与租户条件同时生效。批量更新推进版本，Q47 免除自动领域事件的约定不影响访问控制。
- **幂等与消息。** Q49 的租户范围来自有效上下文。Q80 消息信封允许无租户语义的事件省略租户标识，涉及租户数据的消费者不得据此自动创建平台身份。

## 源码核对与实现缺口

以下是对 NexDDD 提交 bc18d6c 的静态核对。自定义宿主可能已有其他保护，仍需在实际项目验证。

| 位置 | 观察与影响 |
|---|---|
| [租户解析器](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/MultiTenants/Services/HttpContextTenantResolver.cs#L19-L39)和[租户中间件](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/MultiTenants/Middleware/TenantContextAccessorMiddleware.cs#L35-L45) | 当前从 HTTP 头或声明取值，并查找租户。目标设计还需要统一验证当前身份是否有权进入所选租户。 |
| [身份接口](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Auther/IAutherUser.cs#L18-L28)、[静态用户上下文](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Auther/AppUserCtx.cs#L17-L23)和[用户上下文工厂](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/AutherUserContext/AutherUserContextFactory.cs#L23-L38) | 用户 ID 存在 long 和 string 两种表达，租户字段与缺失值处理也不一致。需统一入口和迁移规则。 |
| [租户配置](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/MultiTenants/TenantConfiguration.cs#L49)和[项目模板](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/templates/NexDDD.Ddd.Template/content/src/Company.Project.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs#L22) | 租户模型已有连接信息，模板仍取默认连接。混合部署要验证上下文创建时选择了预期数据库。 |
| [多租户 DbContext](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/MultiTenantDbContext.cs#L24-L61)与[查询仓储](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Repository/ReadableRepository.cs#L719-L741) | 当前已有租户查询过滤与部分保存前赋值。普通查询可选忽略全局过滤，需要明确软删除与租户隔离的独立控制方式。 |
| [写仓储](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/NexRepositoryBase.cs#L46-L77) | 更新与删除存在传入对象和集合语句等不同路径。保存钩子不足以覆盖所有写入方式，需单独验证数据库写入条件与结果。 |

## 建议验收场景

1. 同一宿主连接共库的 A、B 与独库的 C，交替执行相同查询和后台任务。核对目标数据库、可见记录与最终写入范围。
2. 同一用户请求已授权和未授权的租户。缺失租户、无效租户、显式平台操作分别验证，不能互相回退。
3. 列表、详情、计数、导出、汇总与软删除恢复使用相同的业务数据范围。关闭软删除过滤仍然保留租户隔离。
4. 对已跟踪更新、脱离跟踪更新、按主键删除与批量修改分别测试跨租户目标。用新的数据库上下文核实越界记录保持原值。
5. 消息消费和后台任务交替处理不同租户，模拟成功、异常和取消。处理器创建时应已获得正确租户，结束后不得污染下一次执行。
6. 未启用多租户的单体应用可正常使用核心能力。复用 SaaS 模型的私有化部署可以配置固定租户，且不取得平台管理权限。

以上场景尚未执行。第十二轮将继续明确主体标识、切换行为、连接选择、平台访问、写入与过滤器控制等规则。

## 参考资料

- [EF Core 多租户与连接选择](https://learn.microsoft.com/en-us/ef/core/miscellaneous/multitenancy)及[全局查询过滤器](https://learn.microsoft.com/en-us/ef/core/querying/filters)。
- [ABP 多租户与租户作用域](https://abp.io/docs/latest/framework/architecture/multi-tenancy)。
- [OWASP 多租户安全指南](https://cheatsheetseries.owasp.org/cheatsheets/Multi_Tenant_Security_Cheat_Sheet.html)。
