# 独立水电表应用的复跑和边界

先按[接入指南](M8-onboarding.md)检查只启用 Core 和 EF Core Provider 的用法。再在[独立应用](../../v2/tests/WaterMeters/)中启用消息组合。它由仓库外的独立项目演进并归档，复用了两项业务定义 Domain、Statement。项目未引用 NexDDD 或 Trading 源工程。它不改变默认模板。

安装 .NET SDK 10.0.405，按[本地候选指南](candidate.md)准备原包、依赖缓存、本机 Docker 镜像和 OpenSSL。在仓库根目录执行。结果文件夹必须可写，每次创建新的临时服务，不得替换为生产连接。

```bash
bash v2/eng/verify.sh
out=$(mktemp -d)
python3 v2/eng/verify_onboarding.py "$out/first.json"
python3 v2/eng/verify_water.py functional "$out/water.json"
```

水电表脚本在新的临时目录编译该应用，只读本地源，隔离缓存及父目录构建配置。water.dependencies.json 给出精确还原依赖和框架 SHA-256。完整复验会传入 `--packages 本轮目录/packages` 核对目标包。新增直接依赖为 CAP PostgreSQL 事务适配、Redis Provider 和 CAP RabbitMQ 10.1.0。CAP Provider 随适配包引入。外部宿主使用 Microsoft.AspNetCore.App。默认只在 PostgreSQL 17 隔离验证。

- 身份与归属由应用检查。单渠道支付号在租户内唯一，账户与金额组成指纹。先验证收银和租户权限，再处理重复请求。流水唯一索引长期保留。版本冲突只交由框架在确认回滚后重算。命中指定支付唯一约束且确认回滚后才复查历史。处理中或提交未决仅在新作用域核实，证据不足时终止自动处理。
- 同一事务提交账户、流水与 CAP 登记。RabbitMQ 分发两组，设备消费使用独立的 Redis 指令锁。报表和设备各自按租户、支付号、类别约束唯一性。模拟设备回执绑定指令号。账务入账、登记指令和设备确认是不同状态。
- 模拟设备确认有独立的数据库幂等占位。原进程退出后无自动接管，迟到回执与历史事实匹配后才允许人工核实。跨进程只靠核实编号加载持久化证据。注入冲突后即使复原测试金额，仍保留 Manual 和未完成占位，由人工处置。人工核实采用合成身份，不能直接用于真实运营。
- 逐笔核对含期初、期末、每个历史余额、实际 CAP 信封、设备指令、报表和回执。分页、分段、流式导出和汇总复用已授权筛选，SQL 次数分别为 2、1、1、1。未新增定制仓储。批量写入不自动发布领域事件。

此入口是可重复的开发者演练。仍需业务团队独立试用、真实身份权限接入评审和目标环境容量验证。

## 写入控制对照

```bash
out=$(mktemp -d)
python3 v2/eng/verify_water.py limits "$out/limits.json"
python3 v2/eng/verify_water.py smoke "$out/smoke.jsonl"
python3 v2/eng/verify_water.py comparison "$out/comparison.jsonl"
python3 v2/eng/compare_water.py "$out/comparison.jsonl"
```

limits 先测满队列、取消、超时、异常释放与空闲键回收，再中断真实数据库提交后的子进程，并在新进程复查相同支付。另一次提交丢弃响应，只允许按完成记录恢复。两个写进程各有独立准入器，由就绪标志同步开始。标志文件不承担数据互斥。smoke 仅为快速检查，无法替代完整轮次。

A 使用原有限版本重试。B 在同一套调用上增加按租户、账户区分的进程内许可。每键一个写入、最多 31 个等待位，等待上限 30 秒，支付调用限时 90 秒。不同键没有共用写锁。每轮以相同输入、相同期初余额重建试验数据，先确认上一轮 CAP 处理结束。分散 32 个账户及单热点分别按 1、8、32 同时释放。冷热混合为并发 32 时每批交替写入一个热点和分散账户。每档轮换 A/B 顺序，预热后 3 轮各 334 笔。

每个样本从准入前到消息、模拟回执与核验完成。处理器实际重入次数扣除首次，独立于 EF 回滚回调数。整轮独立对账及 CAP 收尾单独计时。每轮直接写 JSONL，失败时保留该批全部样本，停止后续试验并拒绝验收。使用全新的文件名复跑，以免覆盖已存记录。对照源码只属于试点，业务应用和 Core 不默认启用 B。
