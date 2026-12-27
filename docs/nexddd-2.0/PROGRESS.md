# NexDDD 2.0 交接记录

**2026-12-27，M11 事务对齐完成。** [ADR 0016](docs/adr/0016-domain-event-commands.md) 采用 master 的先保存后分发，事件内命令共享事务，外层统一提交。新增[命令检测和逐订阅者追踪](guide/persistence.md)。代码 `194a51b` 通过 20 阶段，132 个用例均已在适用环境通过。另用 PostgreSQL 验证了统一和反向取锁、告警和拒绝。详见[验收报告](../development/M11-acceptance.md)、[逐例证据](../development/M11-results.json)与[30 轮锁顺序实验](../development/M11-lock-order.csv)。本地候选版本 2.0.0-alpha.3，未发布。

**2026-12-25，DOC-03 博客快速开始。** [从空 Web 项目到创建和查询博客](guide/02-getting-started.md)沿用 1.x 的例子，先用内存运行，再[接入 EF Core、幂等和命令锁](guide/blog-persistence.md)。新增 Blog.Api 和 Web 回归测试。实测范围及未运行项见[任务表和验证记录](../development/Blog-quickstart.md)。

**2026-12-24，PERF-01 分发优化。** 复用作用域时，命令和查询分别达到每秒 571 万和 695 万次，均分配 144 B/次。两组 32 并发 HTTP 测试合并后相对 MediatR 落后 4.31%，单组复测仍有波动，真实基础设施集成待验。见[任务表、复跑命令和原始数据](../development/PERF-01.md)。

**2026-12-24，DOC-02 框架使用指南与示例。** [使用指南](../../v2/README.md)从源码运行库存领用，覆盖命令、查询、输入验证与本地事件，并提供商品 HTTP 请求和 EF Core 交易教程。Inventory 已加入解决方案和验证脚本，教程链接纳入回归检查。详见[任务表与验证记录](../development/Usage-guide.md)。

**2026-12-24，DOC-01 中文学习注释。** 根目录规范增加所有手写类型和方法的中文说明要求，先覆盖 2.0 Core 全部源码并添加自动检查与学习阅读顺序。验证及 Windows 测试环境修复见[任务表与验证记录](../development/Core-learning-comments.md)。本次不改变已确认的领域与事务契约。

**2026-12-16，M5 候选验收通过。** 代码基线 `5a3be1e`。三种目标数据库实测、Redis、CAP、候选包、模板和迁移回退均已通过。参见[验收报告](../development/acceptance.md)和[逐例结果](../development/acceptance-results.json)。历史记录中的 SQL Server 待验项已补齐。人大金仓专项仍需目标版本、兼容模式、受支持驱动和测试环境。未发布 NuGet 包。

本地 xiantaibai/NexDDD 的 develop-2.0 从 bc18d6c 开始。远端 master 仍为该提交，远端 develop-2.0 的 62cb361 提供计划与约定。已将同内容的本地设计资料移动到该目录，保留任务表实测状态。未合并分支或推送。

在仓库根目录运行 `bash v2/eng/verify.sh`。需要 SDK 10.0.405、Bash、Python 3 和 nuget.org。当前云环境 SDK 位于 /tmp/dotnet，8.0.428 只用于旧版对照。真实数据库、消息和 T01–T14 的验收结果分开记录，未验证的组合不可发布。

| 任务 | 日期 | 修改和验证命令 | 结果与证据 | 后续工作 |
|---|---|---|---|---|
| M1-01 至 M1-03 | 2026-12-15 | 复核 9f6efa8、0ef9cd2，执行 bash v2/eng/verify.sh | 退出 0，14 通过，0 跳过，Basic 独立还原运行成功，见[基线报告](../development/M1-01-03.md) | M1-04 |
| M1-04 | 2026-12-15 | 按 ADR 0004 注册显式与扫描处理器，执行 bash v2/eng/verify.sh | 退出 0，19 通过 0 跳过。DispatchTests 覆盖混合顺序、嵌套、取消清理、重名、循环上限，Basic 包还原成功 | M1-05 |
| M1-05 | 2026-12-15 | 按 ADR 0002、0014 执行 bash v2/eng/verify.sh | 退出 0，22 通过 0 跳过。ProviderTests 和 ValidationTests 验证释放、重名、隔离、嵌套及循环。空目录由 Core 本地包生成扩展，Basic 纯包引用完成命令、查询、后续事件、Items[1].Amount | M1-06 |
| M1-06 | 2026-12-15 | bash v2/eng/verify.sh，另以 v2/eng/with-database.sh 运行 postgres、mysql | 退出 0，常规 22 通过、1 真实库用例跳过，真实 PostgreSQL、MySQL 各 1 通过 0 跳过。SQL Server 及金仓只还原，见[矩阵](../development/database-matrix.md) | M2-01，缺失环境交 M2-05 |
| M2-01 | 2026-12-15 | bash v2/eng/verify.sh 和 v2/eng/with-database.sh 的 postgres、mysql 两个模式 | 退出 0，常规 22 通过、2 跳过，实库各 2 通过、0 跳过。RepositoryTests 验证双聚合、只读明细、未保存不可见、拒绝外来对象图和保留受限字段 | M2-02 |
| M2-02 | 2026-12-15 | bash v2/eng/verify.sh，另按[矩阵](../development/database-matrix.md)运行两个实库和 Basic.Database | 退出 0，常规 22 通过、3 跳过，实库各 3 通过、0 跳过。QueryTests 抓取 SQL，均为 ORDER BY Amount, Id 和 LIMIT/OFFSET，Slice 无 COUNT。示例商品合计 100.00 | M2-03 |
| M2-03 | 2026-12-15 | bash v2/eng/verify.sh 和矩阵中的实库及示例命令，检查提前保存和重入 | 退出 0，常规 22 通过、4 跳过，实库各 4 通过、0 跳过。UnitOfWorkTests 核对内层失败、关键参与者异常、重复登记写上下文、事件不重放与手动提交。T04 仅本地部分 | M2-04 |
| M2-04 | 2026-12-15 | bash v2/eng/verify.sh、[两库和交易示例](../development/database-matrix.md) | 退出 0，常规 22 通过、11 跳过，实库各 11 通过、0 跳过。TradingTests 验证 T01–T06 本地路径及扣款不足和并发；T06 使用提交后异常注入，非物理网络故障。两个 Basic 和 Trading 样例均通过 | M2-05 |
| M2-05 | 2026-12-15 | bash v2/eng/verify.sh 和 with-database.sh postgres、mysql，另跑 Basic.Database、Trading | 常规 22 通过，12 数据库用例单独在两库各通过 12，示例成功。复查修复意外保存无关变更，SQL 与影响行数见 database-matrix.md。SQL Server 需许可确认，金仓待环境。 | M3-01，可信上下文与混合路由 |
| M3-01 | 2026-12-15 | bash v2/eng/verify.sh 和 with-database.sh postgres、mysql，另跑两个数据库示例 | 常规 23 通过，13 数据库用例在两库各通过 13。确认两种引擎各用两个真实数据库，异常、取消、并发与事务拒绝通过。见 tenancy.md。 | M3-02，数据隔离与写入保护 |
| M3-02 | 2026-12-15 | bash v2/eng/verify.sh 和 with-database.sh postgres、mysql，另跑两个数据库示例 | 常规 23 通过，14 数据库用例在两库各通过 14。T08 复查补齐无版本物理删除、集合写字段保护，核对实际 SQL。见 tenancy.md。 | M3-03，Web 及业务授权与缓存 |
| M3-03 | 2026-12-15 | bash v2/eng/verify.sh 和 with-database.sh postgres、mysql，另跑两个数据库示例 | 常规 26 通过，16 数据库用例在两库各通过 16。Kestrel 两种响应协议通过。T13 撤权拒绝原回执，T14 使用两个官方内存缓存实现和实际 SQL，见 web.md。 | M3-04，实体、变更和操作审计 |
| M3-04 | 2026-12-15 | bash v2/eng/verify.sh 和 with-database.sh postgres、mysql，另跑两个数据库示例 | 常规 26 通过，18 数据库用例两库各通过 18。四种 HTTP 主体、普通告警、关键回滚、批量摘要、跨日原时刻通过。T07、T12 待接真实消息复核。 | M4-01，Redis 独立幂等与失锁处理 |
| M4-01 | 2026-12-15 | bash v2/eng/verify.sh、with-redis.sh 和 with-database.sh postgres、mysql，另跑单库示例 | 常规 27 通过，18 数据库和 3 Redis 用例分别在实库运行。PostgreSQL、MySQL 各 18 通过，Redis 7.4.12 与 PostgreSQL 组合 3 通过。复查修复无事务嵌套策略，见 redis.md。 | M4-02，CAP 与 EF 事务登记、投递恢复 |
| M4-02 | 2026-12-15 | bash v2/eng/verify.sh、with-messaging.sh、with-redis.sh、with-database.sh 两库及消息示例 | 常规 28 通过，另 22 项分环境运行。两库各 18、Redis 3、CAP 组合 1 项通过，真实 RabbitMQ 收到消息。T04、T07、T09、T12 见 messaging.md。复查分离 T04 和 T13 使用的账户。 | M4-03，消费、重投、取消与业务去重 |
| M4-03 | 2026-12-15 | bash v2/eng/verify.sh、with-messaging.sh、with-redis.sh、with-database.sh 两库和双组示例 | 退出 0。常规 29 通过、23 按环境跳过，数据库各 18、Redis 3、CAP 3 通过。补充队列就绪检查，重投、业务去重、取消期间数据库状态、未知提交和重试耗尽通知通过。 | M5-01，诊断与性能基线 |
| M5-01 | 2026-12-15 | bash v2/eng/verify.sh、两库和 Redis、消息套件，按 performance.md 运行两轮 Release 基准 | 常规 29 通过，23 项分环境运行，实库各 18、Redis 3、CAP 3 通过。进程内导出器及日志脱敏已核验。两轮基准各核对 460 份流水与 230 条消息，已记录差异和限制。 | M5-02，候选包、模板和切换回退 |
| M5-02 | 2026-12-15 | bash v2/eng/verify.sh、两库、Redis、CAP 及 [候选和迁移命令](../development/candidate.md) | 退出 0。常规 29 通过，23 项分环境执行，两库各 18、Redis 3、CAP 3 通过。9 包校验一致，5 个消费项目运行，旧入口两次读回 300.00，冲突拒绝，两次对账一致。 | M5-03，回归复验与验收评审 |
| M2-05 | 2026-12-15 | 两库以 --filter FullyQualifiedName~T06 定向验证，另跑 SQL Server 离线测试、verify.sh、两库、Redis、CAP 和示例 | 退出 0。常规 31 通过、24 分环境执行。两库各 19 实库与 2 离线通过、Redis 3、CAP 3 通过。T06 实际断开后重放无重复入账。SQL Server 无许可时脚本按预期退出 2。 | M5-03，核对逐例结果与候选清单 |
| M2-04 | 2026-12-15 | 在独立工作目录执行 verify.sh、两库、Redis、CAP 及两种 PostgreSQL 示例，按 Q66 审查重试边界 | 退出 0。常规 31 通过、26 分环境执行。两库各 21 实库与 2 离线通过，Redis 3、CAP 3 通过。T03 冲突重算得到 350，T06 仍报告未决，拒绝在已有事务内重试。 | 复核 Q31、Q41、Q42 与 M5-03 |
| M2-01 | 2026-12-15 | 在新目录执行 verify.sh、两库、Redis、CAP 和 PostgreSQL 示例，核对 Q31、Q41、Q42、Q44 | 退出 0。常规 31 通过、26 分环境执行。两库各 21 实库与 2 离线通过，Redis 3、CAP 3 通过。单项重复、漏调 Update、集合登记无隐式保存与 UTC 区间边界已验证。 | M5-03，复跑最终候选 |
| M5-03 | 2026-12-15 | 运行 python3 v2/eng/verify_candidate.py，核对[验收报告](../development/acceptance.md)和[逐例记录](../development/acceptance-results.json) | 07eb3aa 对应 8 步退出 0。常规 31 通过、26 分环境执行，两库各 21 实库与 2 离线通过，Redis 3、CAP 3，9 包、模板、迁移通过。未确认 SQL Server 许可，整体退出 2，未完成验收。 | 补验 SQL Server 并更新记录。金仓待指定版本和环境。禁止发布。 |
| M2-05 | 2026-12-15 | 定向运行 SqlServerTranslationTests，执行 verify.sh、with-database.sh postgres 与 mysql 和两个数据库示例 | 原断言在 CAST(1 AS bigint) 上失败。修复后构建零警告零错误、常规 32 通过 26 分环境，PostgreSQL、MySQL 各 21 实库与 3 离线通过。未连接 SQL Server。 | M5-03，更新复验证据。SQL Server 待许可或授权隔离实例。 |
| M5-03 | 2026-12-15 | 以 f58bb2e 执行 python3 v2/eng/verify_candidate.py，另从干净归档构建 2.0 和旧版回调 | 8 步各返回 0，常规 32 通过、26 分环境运行。两库各 21 实库与 3 离线、Redis 3、CAP 3 通过。9 个包校验正常，回退对账成功。旧版 Core 有 311 条警告。汇总退出 2，SQL Server 尚无真实运行证据。 | 待有权使用的隔离 SQL Server 或许可确认后复验。金仓单列专项。 |
| M1-06 | 2026-12-16 | 按已确认的许可在 v2 运行 ACCEPT_EULA=Y bash eng/with-database.sh sqlserver，核对 DatabaseProbe 与镜像摘要 | 驱动报告 16.00.4335，建表、回滚 10.25、提交 20.37 和新连接读取通过。首次套件另有 1 项工作单元测试超时，移交 M2-05。金仓缺版本、兼容模式和测试库，独立列项。 | M2-05，复查 SQL Server 锁等待语义与三库实测 |
| M2-05 | 2026-12-16 | 在 v2 执行 verify.sh、with-database.sh 的 postgres、sqlserver、mysql 及 Basic.Database、Trading。实库 SQL 见[矩阵](../development/database-matrix.md) | SQL Server 首轮 23 通过、1 超时。调整观察语句验证锁错误 1222 和提交后两次可见性，不改业务实现。复跑三库各 21 项实库与 3 项离线通过，均 0 跳过。常规 32 通过、26 分环境，两示例通过。 | M5-03，执行三库全套候选复验 |
| M5-03 | 2026-12-16 | 在已获许可的临时进程运行 ACCEPT_EULA=Y python3 v2/eng/verify_candidate.py，以 5a3be1e 为代码基线，复查空目录构建、[性能基线](../development/performance.md)与[回退](../development/candidate.md) | 退出 0。9 步通过，常规 32 通过、26 分环境执行。三库各 21 实库和 3 离线、Redis 3、CAP 3 全通过，共 58 个不同测试名。9 包校验、5 个消费项目与切流回退通过。已清理临时容器。详见[评审](../development/acceptance.md)。 | 候选可供代码评审。金仓另行专项验证，未推送、合并或发布。 |
