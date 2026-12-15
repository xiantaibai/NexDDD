---
status: accepted
---

# 输入验证、缓存、标识、时间与基础诊断

2026-12-15 · 第十四轮 Q118–Q127

NexDDD 对开发者提供统一的使用约定。可直接复用的 .NET 能力使用官方接口，第三方实现通过可选 Provider 接入。业务实体只依赖领域基础，宿主按项目需要配置验证、数据访问及运行期服务。

## 已确认的决策

| 编号 | 约定 |
|---|---|
| Q118 · B | Core 定义异步输入验证契约，默认支持 DataAnnotations。FluentValidation 由独立 Provider 接入。命令、查询及消息消费可复用同一验证模型，领域对象自行维护业务不变量。 |
| Q119 · B | 验证失败提供包含字段路径、错误码和参数的错误集合，由不同入口解释。无需依赖 HTTP 上下文。 |
| Q120 · C | 缓存优先复用 IMemoryCache、IDistributedCache。NexDDD 补充租户范围的缓存键、类型序列化和便捷方法。Redis 锁、计数等具体能力留在 Provider。 |
| Q121 · C | Core 提供统一的标识生成契约。Guid 使用官方实现，long 通过显式配置的 Provider 生成。应用层在创建聚合前取得标识，要求 long 生成却缺少实现时明确报告配置错误。 |
| Q122 · B | 直接使用官方 TimeProvider 提供时间来源，业务时区解析保持独立。框架的审计、幂等期限与定时逻辑使用可替换的统一时钟。 |
| Q123 · B | 表示时间点的框架字段采用 DateTimeOffset，统一为 UTC 零偏移。营业日、账期等业务日期按相应时区和业务规则计算。 |
| Q124 · A | 默认手写对象映射，查询可直接通过 LINQ 投影得到 DTO。项目可自行使用映射工具，首版不新增公共对象映射契约。 |
| Q125 · B | Core 使用 ILogger、ActivitySource 和 Meter 等官方 API。独立可观测性模块接入 OpenTelemetry，采集与导出由宿主配置。 |
| Q126 · A | 模块通过统一 Builder 及显式 AddXxx 扩展组合，检查重复注册、缺失实现与能力冲突。首版不实现模块依赖引擎或插件目录扫描。 |
| Q127 · B | 普通操作审计写入失败时报告诊断并允许业务继续。已明确要求同事务写入的关键审计失败时，业务事务回滚。已发起提交但结果未知时先核实。 |

## 开发与运行边界

**跨入口验证。** 同一条充值请求分别从 HTTP、后台任务和消息入口进入，输入错误应能定位到同一个字段，例如 Items[2].Amount。入口可以有不同的展示或处置方式。验证错误集合仅描述输入问题，沿用 Q29 的业务返回约定。命令处理前必须完成所需授权，尤其不能先返回之前的幂等结果。格式合法不代表账户状态允许充值。

**嵌套数据。** 官方 Validator.TryValidateObject 不会自动递归验证属性引用的对象。集合与嵌套 DTO 如果声明了子项约束，应明确采用逐项验证或业务专用验证器，并测试字段索引。对已经由宿主验证的同类规则应避免把同一个错误报告两次。复杂异步查询可以走专用验证器，最终写入仍需数据库约束保障。

**缓存。** 对同一设备号，不同租户的缓存键应不同。组织数据权限或用户权限会改变返回值时，缓存需要体现相应范围，或仅缓存授权前可安全共享的底层数据。业务幂等、分布式互斥与普通缓存的失败语义不同，不能用缓存读取代替交易是否成功的核实。

**应用标识。** Q16 的 long 便利基类决定主键的常用类型，Q121 规定标识来源。业务可以显式传入已有主键。只有实际请求自动生成 long 标识时才需要生成器。现有 Yitter 适合放在可选 Snowflake Provider，EF 和幂等存储也应通过约定取得所需标识。支付方交易号必须在重试时稳定，不能用每次新生成的内部 ID 代替。

**时间。** 审计记录和消息保存同一个 UTC 时间点。假设到账时间为 2026-12-15T16:05:00Z，在按上海自然日结算的系统中属于 12 月 16 日，按 UTC 自然日结算时属于 12 月 15 日。营业日不应依赖服务器本地时区。PostgreSQL 中需要另存业务所需的时区标识，不能依赖时间戳字段还原租户时区。历史 DateTime 数据迁移前先确认其原始语义。

**诊断与审计。** 一般审计失败应有可观察的失败信号，避免在同一故障存储上循环记录。若资金操作声明关键审计，需提前验证存储能加入本地事务，未写成时拒绝提交。提交确认丢失与审计登记失败是两类情况。诊断日志或追踪导出成功均不能替代关键审计凭证。

## 现有代码与迁移位置

| 位置 | 需要处理的差异 |
|---|---|
| [Core 包引用](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/NexDDD.Core.csproj#L11-L15)和[验证管线](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/DataValidation/Behaviors/ValidatorBehavior.cs#L15-L46) | 当前直接依赖第三方包，命令验证同步调用并访问 HttpContext。将第三方实现移到适配包，应用管线统一表达错误。 |
| [缓存实现](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Redis/StackExchangeRedisHelper.cs#L70)和[雪花 ID 接口](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.Snowflake/ISnowflakeIdGenerator.cs#L12) | 保留有价值的具体 Provider，通用能力不得要求应用依赖某一组件。 |
| [时钟](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/TimeZone/Clock.cs#L18)与[数据库幂等存储](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Provider.EntityFrameworkCore/Idempotency/DbIdempotencyStore.cs#L43) | 统一时间来源。多节点的时钟一致性、实际数据库时间精度与 Redis 到期行为仍需要集成验证。 |
| [商品查询模板](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/templates/NexDDD.Ddd.Template/content/src/Company.Project.Application/Products/GetProductQueryHandler.cs#L32)和[诊断桥接](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Observability/Internal/NexDddDiagnosticListenerBridge.cs#L92) | 延续 DTO 投影及独立诊断模块，迁移时避免同一操作产生重复追踪信号。 |
| [注册入口](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/App/Extensions/AppServiceCollectionExtensions.cs#L34)和[配置选项](https://github.com/xiantaibai/NexDDD/blob/bc18d6c/src/NexDDD.Core/App/Options/AddNexDDDOptions.cs#L38) | 注册与配置应属于当前宿主。两个服务容器使用不同模块时不会因全局可变配置互相影响。 |

## 建议验收场景

1. 在没有 HTTP 上下文的宿主中分别提交含两个非法字段的命令、查询和消息，核对字段路径、错误码及参数。嵌套明细至少包含一个非首项错误。
2. 两个租户查询相同设备号，验证本地和分布式缓存不会串用结果。更换用户数据范围后再次验证。
3. 仅使用 Guid 或显式传入标识的项目可以独立启动。使用 long 生成器的样例验证缺失配置、正确注册和重复注册行为。
4. 替换时间来源，推进到处理超时与完成保留到期两个时点。检查跨午夜结算、数据库读写和消息反序列化后的时刻是否一致。
5. 分别关闭和启用可观测性导出，验证业务结果一致，关键操作具有可关联的诊断信息且未记录完整敏感载荷。
6. 注入普通审计写入失败及关键审计写入失败。前者可完成业务并产生告警，后者连同业务、数据库幂等完成标记及待发记录一并回滚。

以上为已确认的目标与建议验收场景，未执行运行时测试。各项实现的交付次序另见范围评审草案。

## 参考

- [DataAnnotations 验证边界](https://learn.microsoft.com/en-us/dotnet/api/system.componentmodel.dataannotations.validator.tryvalidateobject)、[分布式缓存](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/distributed)。
- [TimeProvider](https://learn.microsoft.com/en-us/dotnet/standard/datetime/timeprovider-overview)与 [Npgsql 时间映射](https://www.npgsql.org/doc/types/datetime.html)。
- [.NET 自定义追踪](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/distributed-tracing-instrumentation-walkthroughs)与[指标](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-instrumentation)。
