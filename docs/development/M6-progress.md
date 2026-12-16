# M6 开发与复验记录

基线 32ee80a，原工作区干净。按 [计划](M6-plan.md) 顺序执行。下文脚本相对 v2，常规验证均包含 Release 编译、离线用例、架构、Core 打包及 Basic。分环境测试单列。每次提交前检查变更和 git diff --check。提交号在下一次记录时补录。

- M6-01 开始。按 Q54、Q58–60、Q75–77、Q85–87 区分未调用业务、确认回滚与结果待核实。
- M6-02 至 M6-07 待执行。

## M6-01 消费恢复

- 复现基线的两处失败。Core 的 FailedBeginReleasesOnlyThisClaim 读到残留记录，NonTransactionalFailureAfterEffectMustBeVerified 收到可重试分类。
- 修复 Consumption.cs 的业务入口及回滚判断，保留原重载，按订阅设置两种期限。Recovery.cs、DatabaseIdempotency.cs 和 RedisStores.cs 新增可选的快照核实能力。CapConsumer.cs 隔离失败通知。EfUnitOfWork 已有结果回调与提交未知处理，沿用原事务边界。详见 [消费恢复步骤](messaging.md)。
- 自审重点为旧执行者、未决提交、同组重投和不同组独立。超时不授权接管。运维必须确认原进程停止且业务证据明确。原数据库需评审 NexExecutions.Until 的精度迁移。
- MySQL 首轮 24/25，毫秒被取整。单设精度后 23/25，T05 也无法匹配原值。改为显式 UTC 转换并保留微秒，定向两例和整套重跑均通过。原始断言未放宽。
- bash eng/verify.sh 常规 34 通过，28 项分环境。with-database.sh 三库各 25 通过，with-redis.sh 4 通过，with-messaging.sh 3 通过，Basic.Database 与 Trading 隔离样例通过。Release 编译无警告。M6-01 完成。

## M6-02 统一幂等行为

- M6-01 提交 6de0891。M6-02 在 Contracts.cs、DatabaseIdempotency.cs、RedisStores.cs 区分处理中与已到期的完成记录。数据库以条件更新同时写入所有者、指纹和期限。DatabaseIdempotencyCleanup.cs 提供显式分批清理。
- Posting.cs 复用唯一流水投影核对回执。原索引保留，改变账户、借贷或金额均拒绝。自审覆盖无指纹重新领取、并发接管、迟到完成与释放、清理状态二次过滤。Redis 丢失数据仍需核对业务库，详见[数据库指南](database-matrix.md)。
- bash eng/verify.sh 常规 34 通过，32 项分环境。with-database.sh 三库各 28 通过，with-redis.sh 5 通过。StoreContract 和 ExpiryTests 均通过。M6-02 完成。

## M6-03 Builder 与候选包示例

- M6-02 提交 1793b81。DispatchExtensions、ProviderExtensions、IdempotencyBehavior、Locks、EntityFrameworkExtensions 支持 EF 先登记，校验标准顺序、默认依赖、名称和生命周期。Trading 和 ConsumerHost 使用新顺序。验证时不构建临时容器，不解析租户业务服务。
- 自审确认 Q25 自定义行为相对顺序不变。缺少策略所需组件在启动失败。运行时选择的名称需额外 RequireProvider。示例与候选流程见[组合说明](candidate.md)。
- bash eng/verify.sh 在增加启动顺序负例后 38 通过，32 项分环境。PostgreSQL 30/30（之后新增 1 个离线顺序检查）。python3 eng/verify_release.py 生成 9 个候选，五种组合和 Basic、Combined 均通过。M6-03 完成。

## M6-04 CAP 路由

- M6-03 提交 b665a7c。Core 的 ConsumerRoute 描述不依赖 CAP。CapRoutes.cs 双向校验桥接方法和显式消费注册。样例集中 PaymentRoutes 常量。保留独立发送包和 PostgreSQL 事务适配。
- 自审选择显式桥接，不生成动态订阅类。检查可定位错组、遗漏、重复和版本冲突。无法推断方法体，仍依赖双组实测。RouteTests、ConsumptionTests 覆盖配置与失败通知，真实告警首个接收器抛错后仍能送达其他接收器。
- bash eng/verify.sh 常规 39 通过，32 项分环境。with-messaging.sh 实际 4/4，通过 PostgreSQL、RabbitMQ、Redis 的双组与故障复验。M6-04 完成。

## M6-05 EF 仓储与查询

- M6-04 提交 3e66cd1。复用现有 ILinqQuery、泛型仓储、分页分段及集合写入口，增加 PaymentReport、Trading 运行入口和 StatementTests。BulkTests 追加集合新增保存后回滚断言。详见[交易对账](database-matrix.md)。
- 三库首轮均为 31/32，新检查误把参数 Account 当成 COUNT，改为核对 COUNT 或 COUNT_BIG 函数调用。保留原有全部用例，另断言 Page 两条 SQL、Slice 与导出各一条、数据库端 SUM 和 EXISTS、访问范围与无跟踪。
- 自审确认该组合没有逐行查询。未增加 ORM 封装。AddRangeAsync 是工作单元内集合新增，保留已有领域事实。直接使用 EF 原生 API 的受信业务代码仍须遵守权限边界。
- bash eng/verify.sh 常规 39 通过，33 项分环境。with-database.sh 三库各 32/32。M6-05 完成。

## M6-06 外部 Provider 规范

- M6-05 提交 d6c9c5f。复用独立的 Company.NexDDD.Ids，使用公开 Builder 和官方 DI 替换默认 Guid 生成器。Basic 同时校验命名 v4、默认 v7、取消和 long 序列隔离。verify_package.py 加查扩展包的唯一直接依赖与程序集清单。见[自定义 Provider 开发指南](provider-development-guide.md)。
- 自审核对不需要改动 Core，扩展包不内嵌框架程序集。计数器仅用于进程内演示。预发布包只在本机隔离源使用。
- bash eng/verify.sh 常规 39 通过，33 项分环境。独立包还原、pack、仅引用 Core 的包清单、默认替换与 Basic 输出均通过。M6-06 完成。

## M6-07 源码与故障边界

- M6-06 提交 dcd54a2。审查 v2 运行库、测试、模板、样例、基准和脚本，静态遍历 117 个 C#、Python 和 Bash 文件。详见 [Provider 审查](M6-provider-review.md)。原 ADR 与 M5 逐例记录保持不变。
- IdempotencyBehavior / UnitOfWorkBehavior 记录真实结束结果，非事务失败及提交后外层行为失败保留 Redis 占位。DataAccess 按本次保存和映射类型复用写规则。OperationContext 拒绝重复租户配置。Publishing 缓存不可变契约。新增依赖边界和中文注释检查。候选脚本扩大源码状态检查范围。
- 首轮抽取测试连接配置产生 CS0029 和 CS1061，统一为字符串后 Release 构建无警告无错误。with-database.sh postgres 32/32，with-redis.sh 7/7，新增失败重投场景执行次数均为一。自审确认未缓存授权闭包，仍检查每条记录的原值和新值。提交未知不能靠时间单独决定恢复。
- bash v2/eng/verify.sh 常规 45 通过，35 项分环境。架构 12、Core 23、数据库离线 6、消息离线 2、Web 2。M6-07 源码整改完成，进入最终组合验收。
