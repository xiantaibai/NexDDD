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
