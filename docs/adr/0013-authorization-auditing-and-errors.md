---
status: accepted
---

# 认证授权、分层审计与可替换的错误响应

2026-12-15 · 第十三轮 Q108–Q117

NexDDD 为 HTTP、命令、查询、后台任务及消息消费者提供统一的身份和授权契约。具体登录、权限管理和审计存储按项目接入。领域错误保持独立，Web 层使用默认且可替换的错误响应。关键目标是在直接执行应用逻辑、命中幂等结果和发生内部故障等路径上，仍有清晰的权限与公开信息边界。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q108 · C | 基础认证沿用 ASP.NET Core 官方体系。官方可提供 JWT、OpenIddict 等可选接入，Core 定义当前身份契约，用户管理及登录流程由业务负责。 |
| Q109 · C | 同时支持接口层和应用层授权。命令与查询入口可声明业务权限，后台任务与消息消费同样执行必要的授权。授权检查在返回幂等命中结果之前完成。 |
| Q110 · B | 提供统一权限检查接口，由业务实现实际规则，可通过适配复用官方策略授权。Core 不内置完整 RBAC 管理模型。 |
| Q111 · C | 同时支持简单权限特性和独立权限策略类。需要授权却没有可用检查实现时明确失败。 |
| Q112 · B | 实体审计通过能力接口组合，提供少量预设基类。EF Core Provider 自动维护创建与修改信息，字段命名与时间类型另行确定。 |
| Q113 · D | 应用可配置操作审计范围，默认记录命令的基础信息，查询可按需启用。默认不采集完整请求与响应。 |
| Q114 · B | 数据变更审计显式启用，由 EF Core Provider 基于跟踪信息采集，可排除或脱敏字段。绕过变更跟踪的路径单独说明覆盖范围。 |
| Q115 · C | 通过审计存储契约支持不同 Provider。关键变更审计可与业务同事务写入，失败操作需要独立记录途径。 |
| Q116 · C | 使用强类型业务错误定义，内部采用稳定字符串错误码，提供默认说明及可选参数。消除错误码与消息的调用歧义。 |
| Q117 · C | Web 层支持可替换响应策略。默认成功返回原始业务数据，失败返回 ProblemDetails，保留真实 HTTP 状态。可通过适配支持旧项目格式。 |

## 退款场景中的授权与审计

租户 A 的员工申请退还一笔订单，随后由消息消费者通知设备服务。

1. 验证操作主体及目标租户。接口认证不能替代退款权限和具体订单数据范围的检查。应用层直接执行该命令时仍要执行声明的权限判断。
2. 同一退款请求再次进入，即使命中已完成的幂等记录，也须先确认当前主体仍有权获知该结果。记录当前主体与原始业务发起者时分别表达其用途。
3. 创建退款记录、修改订单和登记可靠通知时，实体审计维护创建或修改信息。按项目启用的关键变更审计与对应业务一同提交。
4. 事务回滚时，业务变更和同事务审计一并撤销。若需要记录失败尝试，通过独立审计途径记录操作及失败原因。提交结果未知时不得把记录直接记成确定失败或成功。
5. Web、后台任务和消息适配分别解释处理结果。HTTP 错误响应不泄露内部异常。消息失败仍按 Q86 的分类交给 Provider，不能因为套用友好错误格式就报告消费成功。

## 各类审计的职责

| 类型 | 基础内容与维护方式 | 需要明确的边界 |
|---|---|---|
| 实体审计 | 创建、修改时间与操作者信息。通过可选接口声明，持久化适配维护。 | 不同用户 ID 和系统、服务主体需能追溯，不能强制转成已有 long 用户列后丢失身份。 |
| 操作审计 | 租户、主体标识及类型、操作、可用的资源标识、TraceId、耗时、结果、错误码和时间。 | 资源 ID 在执行开始时不一定已经存在。普通查询默认不扩大采集范围。 |
| 数据变更审计 | 显式选择的实体、字段及前后差异。 | 跟踪器的原始值仅表示该跟踪实例已知的值。脱离跟踪更新不一定具有真实数据库旧值，批量集合语句也不经过普通跟踪流程。 |

原始异常、请求内容和字段差异并非都适合进入审计存储。密码、访问令牌、连接信息及敏感业务字段应按明确的排除或脱敏策略处理。结构化操作记录也不能代替账务流水、业务对账或设备执行回执。

普通审计可以接入结构化日志、独立数据库或分析存储。要求与资金变更原子生效的记录，应使用可参与业务事务的存储。仅把消息送到独立队列不能证明两边已经共同提交。各类审计写入失败如何影响业务、批量审计粒度和采集限额，需在实现前进一步确定。

## 错误契约与公开响应

| 层次 | 约定 |
|---|---|
| 领域 | 使用自有的领域异常与错误定义，保留 Q20 的错误码和参数，不依赖 HTTP、本地化服务或全局容器。 |
| 应用 | 允许直接返回业务结果，沿用 Q29。验证失败、授权失败、并发冲突及内部故障应可供适配层识别。 |
| Web | 将可公开错误映射到相应 HTTP 状态和 ProblemDetails，按需增加 code、traceId 等扩展。旧响应格式由显式适配处理。 |
| 运行日志 | 保留受控的内部诊断信息并使用关联标识定位。未知异常对调用者提供统一安全提示。 |
| 消费与任务 | 沿用各自的失败、重试和结果核实机制。不能把可公开错误说明直接解释成处理成功。 |

ErrorDefinition 的构造、参数绑定和错误码注册可以使用示意 API 表达，尚未冻结签名。默认文案可以供没有本地化资源时使用。多语言资源、错误分类和 HTTP 状态映射应通过适配扩展，避免将特定 Web 协议写入领域类型。

## 源码依据与迁移重点

以下为对 NexDDD 提交 bc18d6c 的静态检查。

| 位置 | 现状与目标 |
|---|---|
| [授权处理器](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Authorization/AppAuthorizeHandler.cs#L72-L115) | 两个扩展方法默认返回 true，随后处理尚未满足的要求。重构时仅确认自身负责的授权要求，声明权限却缺少实现不得放行。 |
| [实体审计字段](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/DatabaseAccessor/BaseEntity.cs#L15-L25)与[保存钩子](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/AppDbContextBase.cs#L147-L165) | 已有部分时间与用户字段，用户 ID 使用 long。需与 Q98–Q99 的字符串身份和主体类型协调，完善自动维护及旧数据迁移。 |
| [商品错误定义](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/templates/NexDDD.Ddd.Template/content/src/Company.Project.Application.Contracts/Products/ProductErrorCodes.cs#L12-L17)、[模板调用](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/templates/NexDDD.Ddd.Template/content/src/Company.Project.Application/Products/CreateProductCommandHandler.cs#L34)及[异常重载](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Exceptions/ExceptionHelper.cs#L40-L59) | 字符串错误码会优先匹配错误消息重载，无法保留预期错误码。强类型定义及明确命名入口应消除此类歧义。 |
| [公开错误与未知异常](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/Exceptions/ExceptionHelper.cs#L110-L188) | 已区分内部与公开模型，但未知异常仍可能使用内部文本。保留扩展点并调整默认公开策略。 |
| [统一状态码处理](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/UnifyResult/UnifyContext.cs#L140-L147) | 配置为空时经过该分支可能返回 200。新默认策略保留 HTTP 状态，旧项目需要显式选择兼容行为。 |

## 建议验收场景

1. 同一退款权限分别通过 HTTP、命令直接调用、后台任务及消息消费验证。缺少授权实现、无权限及幂等命中返回均不得绕过所需检查。
2. 对用户、系统与服务身份保存实体，核对时间及操作者信息。排除字段与敏感字段不得进入可公开响应和默认审计载荷。
3. 启用数据变更审计后，分别验证跟踪更新、脱离跟踪更新及集合写入。无法获得可信旧值的路径需要明确标识，不能伪造原值。
4. 关键变更与其同事务审计一起提交和回滚。另测失败操作的独立记录，以及提交结果未知的处理路径。
5. 商品 SKU 重复、订单不存在、无权限、并发冲突和未知数据库异常分别产生预期错误码及状态。未知异常不公开内部消息，诊断信息可按 TraceId 关联。
6. 新项目采用默认 ProblemDetails，旧项目显式选择原有响应格式。两者都保持应用处理器返回值和领域契约独立。

以上场景尚未执行。本轮保存架构约定，尚未修改 GitHub 源码。

## 参考

- [ASP.NET Core 策略授权](https://learn.microsoft.com/en-us/aspnet/core/security/authorization/policies)及[API 错误处理](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling-api)。
- [RFC 9457 Problem Details](https://www.rfc-editor.org/rfc/rfc9457.html)。
- [OWASP 日志指南](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html)。
