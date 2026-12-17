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
