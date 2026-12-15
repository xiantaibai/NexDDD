# NexDDD 2.0 项目及模块目录规范

2026-12-15 · 对应 ADR 0001、0002、0014、0015

**对使用者提供一个 NexDDD.Core 包。** 下列为建议的目标目录、程序集和命名空间。按安装边界拆项目，按职责分文件夹。示例名和单 Core 约束已确认，其他包名和目录可在实现时调整。

## 一、解决方案

| 位置 | 用途 | 验收规则 |
|---|---|---|
| `NexDDD.slnx`、`global.json` | 汇总项目和指定 .NET 10 SDK | 实现时固定可还原的 SDK，CI 和本地一致 |
| `Directory.Build.props`、`Directory.Packages.props` | 编译选项、版本及集中包管理 | 依赖只在需要的项目引用，禁止全局注入第三方运行依赖 |
| `src/NexDDD.Core/` | 唯一核心程序集 | 只发布一个核心 NuGet 包 |
| `src/NexDDD.AspNetCore/` | Web 请求、认证适配、响应 | 控制台不需要该包 |
| `src/Providers/NexDDD.Provider.*/` | 每种能力独立实现 | 单个项目只承担能单独安装的能力集合 |
| `src/Integrations/NexDDD.Integration.*/` | 跨组件协同 | 允许依赖双方 Provider，任一方不得反向引用 |
| `src/NexDDD.Observability/` | 遥测接入 | 导出端点与采样规则归宿主 |
| `samples/`、`templates/` | 可执行用例与项目模板 | 示例解释业务，模板仅保留启动所需内容 |
| `tests/` | 单元、集成、架构、故障恢复测试 | 测试依赖不得进入生产包 |
| `eng/` | 打包清单、版本检查、验证脚本 | 同一清单驱动打包与验收，未列项目显式报告 |
| `docs/adr/`、`CONTEXT.md` | 已确认决策与统一术语 | 行为变更增加决策记录，保持旧记录可追溯 |

## 二、Core 内部模块

核心模块统一放在 `src/NexDDD.Core/` 下。建议命名空间采用 `NexDDD.<模块>`，同一能力的公开接口、选项和默认实现放在一起，内部实现使用 `internal`。下表中的组合目录可以按规模建立子目录，不产生额外安装步骤。

| 目录 | 放入的类型或机制 | 不应出现 |
|---|---|---|
| `Domain/` | IEntity、IAggregateRoot、实体与聚合基类、值对象、能力接口、事件来源、领域异常 | IServiceProvider、EF 特性、容器访问、自动生成主键 |
| `Dispatching/` | Command、Query、各自的处理器和分发器、统一入口、通用和专用管线 | MediatR 类型、事务驱动 |
| `DomainEvents/` | 本地分发、事件队列、逐个等待、异常传播 | 网络发送或投递线程 |
| `Validation/`、`Errors/` | 异步验证、DataAnnotations、字段路径和稳定错误定义 | HTTP 响应、第三方验证结果类型 |
| `Repositories/` | 读写、只读、可选 LINQ、批量、分页和分段契约 | DbSet、Include 等 ORM 专属签名 |
| `UnitOfWork/` | 事务参与、生命周期、嵌套和仅回滚状态 | DbContext、CAP 事务类型 |
| `Idempotency/`、`Locking/` | 业务键、执行者、处理结果、存储与锁契约、命令策略 | Redis 连接、特定数据库 SQL |
| `IntegrationEvents/` | 信封、契约、发布、订阅、消费管线、失败通知 | CAP SDK、内置发件箱调度器 |
| `Context/`、`MultiTenancy/` | 主体、追踪、租户范围、校验、过滤器与连接解析契约 | HttpContext、组织表、固定租户目录 |
| `Authorization/`、`Auditing/` | 权限检查、数据范围、操作与变更审计契约 | 菜单后台、业务角色表 |
| `Caching/`、`Identity/`、`Time/` | 官方缓存助手、ID 契约、Guid 默认实现、时区解析 | 强制 Redis、雪花 SDK、自建系统时钟 |
| `Diagnostics/`、`DependencyInjection/` | 日志、ActivitySource、Meter、Builder、注册校验 | 采集器配置、全局可变容器、动态插件加载器 |

领域代码只引用 BCL 和同一核心包中满足 BCL 限制的领域类型。编译器不会自动禁止同一程序集内跨模块依赖，因此架构测试需对领域命名空间做类型引用分析，同时检测整个 Core 的包图与公开签名。诊断与依赖注入可在外围组装领域类型。

## 三、外层项目与依赖

| 包名建议 | 直接依赖方向 | 负责的内容 |
|---|---|---|
| NexDDD.AspNetCore | Core、ASP.NET Core | 认证和 JWT 接入、租户入口、ProblemDetails、旧响应策略 |
| NexDDD.Provider.EntityFrameworkCore | Core、EF Core | 模型映射、默认仓储、保存流程、数据库幂等、变更审计与并发检查 |
| NexDDD.Provider.Cap | Core、CAP | 发布、消费、重试与通知映射，无 NexDDD EF 依赖 |
| NexDDD.Integration.Cap.EntityFrameworkCore | 上述两个 Provider | 绑定实际本地事务，逐数据库接入对应存储。方言引入额外依赖时再拆适配，避免强装其他驱动 |
| NexDDD.Provider.Redis | Core、Redis 客户端 | 可选缓存、幂等、锁，每项显式启用 |
| NexDDD.Provider.Snowflake | Core、选定 ID 实现 | long 生成策略与节点配置 |
| NexDDD.Provider.FluentValidation | Core、验证组件 | 将组件错误转成统一字段错误 |
| NexDDD.Provider.OpenIddict | Core、OpenIddict，按需 Web | 可选身份服务接入 |
| NexDDD.Observability | Core、OpenTelemetry | 接入选定的诊断源，导出和资源属性交由宿主 |

数据库驱动优先由宿主或方言适配引用。一个 PostgreSQL 应用无需安装 MySQL 或 SQL Server 驱动。可选包的开发与发布以通过测试的能力为准，目录存在不代表已完成支持。

## 四、两个示例的演进

### NexDDD.Samples.Basic

M1 先用单项目。`Products/` 放商品聚合、创建命令、读取查询和本地事件，`Storage/` 放示例内存实现，`Program.cs` 只做注册和调用。M2 增加 EF 模式，补改名、删除、筛选、数量统计与下一页。M3 增加可选 API 宿主，保留控制台入口。M5 用已打包依赖再跑两种模式。

普通功能按用例组织，例如 `Products/ListProducts/` 内包含查询参数、处理器及 DTO。新增商品、分类等聚合时，只有专有加载行为才引入自定义仓储。验收时检查不存在空壳仓储与控制器内重复筛选。

### NexDDD.Samples.Trading

| 建议子目录 | 维护者放入的代码 | 依赖限制 |
|---|---|---|
| `Domain/Accounts/` | 账户、金额不变量、充值与扣费事件 | Core 的领域能力 |
| `Application/Recharge/`、`Deduct/` | 业务策略、命令、处理器、流水规则 | 领域模型与 Core |
| `Application/Statements/` | 可复用查询条件、DTO、专用查询接口 | 不把 IQueryable 传给 API 调用方 |
| `Contracts/` | 到账事件、版本与消息字段 | 只公开业务必要字段，避免引用聚合 |
| `Infrastructure/` | EF 映射、迁移、索引、审计和组件适配 | 实现应用侧接口 |
| `Api/`、`DeviceWorker/`、`ReportWorker/` | 宿主与各自的事务入口 | 分别注册所需能力，消费组独立 |

M2 先在单进程执行真实数据库交易，M3 运行 API，M4 启动两个消费者。收费服务和设备服务使用各自的工作单元。该目录供样例展示拆分方法，小型业务可以先用同项目内目录。

## 五、增加一个自定义 Provider

1. 新建独立包，例如 `Company.NexDDD.Ids`，只依赖已发布的 Core 和自身 SDK。项目不得使用框架内部类型或要求源代码友元访问。
2. 实现公开接口。把组件配置、生命周期、异常翻译和取消处理封装在该包内，提供一个 Builder 扩展。
3. 验证默认与命名选择、重复名称、缺失配置、作用域隔离和释放。需要事务时声明支持范围，运行时核对实际连接和事务。
4. 在干净样例中只替换宿主注册，保持聚合与处理器源码不变。将测试结果、最低 Core 版本和不支持的能力记录在包说明中。

## 六、持续集成检查

| 测试目录 | 必须拦截的回归 |
|---|---|
| `tests/NexDDD.Architecture.Tests/` | Core 传递引入第三方、领域使用官方扩展层、公开 API 泄漏组件类型、独立 Provider 互相依赖 |
| `tests/NexDDD.Core.Tests/` | 多容器互相污染、管线乱序、单处理器冲突、领域事件漏发或重复分发 |
| `tests/NexDDD.Provider.Contracts/` | 两种数据库同一查询结果不一致、隔离谓词缺失、版本未推进、映射不兼容 |
| `tests/NexDDD.Integration.Tests/` | 事务绑定缺失、组件互换后语义改变、权限和错误协议失效 |
| `tests/NexDDD.Recovery.Tests/` | 崩溃、超时接管、重复投递、取消后误报成功 |
| `tests/NexDDD.Packaging.Tests/` | 清单漏包、模板偷用项目引用、全新宿主无法还原或启动 |

打包流水线比对可发布项目集合、发布清单和实际 nupkg 文件。按目标框架检查解包后的 nuspec、消费项目的还原图及程序集元数据。测试工具和构建工具独立于 Core 的生产依赖。
