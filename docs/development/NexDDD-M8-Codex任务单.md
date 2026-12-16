# NexDDD 2.0 · M8 首个业务团队独立接入与可靠性验证

建议任务单 · 2026-12-16 · 评审基线 [develop-2.0 的 c6ef8a6](https://github.com/xiantaibai/NexDDD/commit/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b)

## 给 Codex 的启动指令

在 xiantaibai/NexDDD 的 develop-2.0 开发线上，阅读 AGENTS.md、docs/nexddd-2.0/PLAN.md、相关 ADR、M7-acceptance.md、M7-pilot.md 和 M7-results.json。核对当前分支与上述评审基线的差异，保留其他人的工作和历次验收记录。按 M8-01 至 M8-05 依次执行。先用测试确认问题，再做最小修改，每项完成后复查差异并按任务本地提交。在 docs/development/M8-progress.md 记录命令、实际结果、失败与待验项。环境不足时继续可独立完成的部分，禁止将缺失的验证记作通过。

本轮检验一名应用开发者从空目录开始，能否只用文档和 NuGet 包完成水电表业务接入，并在重复回调、处理进程中断和设备回执迟到时核对结果。保持 NexDDD.Core 只有微软官方依赖，领域层只用 BCL，沿用统一 Builder。业务规则留在应用层或示例。仅用临时隔离服务、合成交易和模拟设备。不得连接生产、调用真实支付渠道、操作真实设备、修改 master、推送、合并或对外发包。

## 为什么做这一轮

| 已核对的事实 | 下一步要验证的判断 |
|---|---|
| [M7 验收记录](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/docs/development/M7-acceptance.md)与[原始数据](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/docs/development/M7-results.json)对应源码 dfc04de，归档提交仅改三个记录文件。六组按名称去重共 94 项，原 80 项均保留，11 个阶段退出码为 0 | 让下一轮脚本能拦截 M7 新增用例丢失 |
| [首页](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/README.md#L7-L27)仍列 M6 的 80 项，并把 alpha.1 写成当前版本。[版本配置](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/Directory.Build.props)和 M7 记录均为 2.0.0-alpha.2，包含 10 个本地候选包 | 开发者按首页应能找到正确包、匹配版本、接入步骤和限制 |
| [模板](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/templates/NexDDD.Templates/content/NexStarter/Program.cs)用内存字典。[隔离验包脚本](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/eng/verify_release.py#L63-L88)会复制并改写仓库示例的项目引用。M7 已验证独立还原，但完整[充值试点](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/tests/NexDDD.Pilot/NexDDD.Pilot.csproj)仍引用示例工程 | 让新团队无需复制 Trading 和框架源码就能实现自己的业务 |
| [试点计量](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/tests/NexDDD.Pilot/Measurement.cs#L4-L41)中并发为 1，120 笔样本的 P95 为 203.292 ms，两个库共 8099 次调用，包含核验和后台工作 | 分开测请求响应、消息处理、模拟回执和验收成本，才能判断哪里值得优化 |
| [恢复逻辑](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/tests/NexDDD.Pilot/Faults.cs#L54-L76)先写审计，再更新占位，最后补写结果审计。已演练无效果和已生效两种路径 | 验证有指令无回执、审计与恢复之间中断、两人同时核实时能否明确处置 |

以上来自仓库记录、源码复核及独立的 Python 局部检查。未重新运行 .NET 和容器全套验收。以下为建议工作范围，正式发布另行决策。

## M8-01 · 先固定回归基线和接入入口

1. 先写失败测试。在 M7 结果的临时副本中从常规及三库组同时移除 `UpgradeAndRollbackPopulatedExecutions`，再模拟遗漏一个 Snowflake 用例、一个适用环境跳过、同名用例状态变更。不得改动原始 JSON。[现有历史比对](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/eng/verify_candidate.py#L86-L93)以 M6 为基准，单独执行该片段时第一种输入仍被计为新增 13 项。确认修复后每种退化均被定位到组和测试名，合法新增能单列。
2. 分开配置“历史用例基线”和“升级所用的历史包”。回归基线改为 M7 的 94 项、六组状态。保留 M5、M6 历史证据。原有 36 项分环境执行的测试按适用组判断。不得只按总数判定，也不得因缺少环境把必测组合删掉。
3. 核对 [历史包预热](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/eng/candidate_evidence.py#L56-L82) 与 [候选包操作指南](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/docs/development/candidate.md)。将现行步骤置顶，M5、M6 标为历史，区分临时打包、完整验收和本机交接。首页链接到当前验收、候选版本、可选模块、快速开始和不支持的组合。旧包缺失要在耗时任务前提示，仍可单独跑干净安装和不依赖旧包的检查。
4. 增加轻量检查，至少发现首页当前版本与配置不符、现行包数与清单不符、现行指引链接失效。不要用全仓替换改写历史版本。

**通过条件**　保留正常 M7 结果时校验成功，删例的反例会失败。全新环境能明确看到哪些验证可运行、哪些必须取得原始包。只改文档和测试时无需另发版本。

## M8-02 · 从空目录完成一条真实的开发路径

- 保留 `dotnet new nexddd` 的最小用法。以单独的可执行接入指南或可选模板参数提供 PostgreSQL 路径，不给默认模板强制安装 EF、CAP、Redis 或 Snowflake。
- 在仓库外、隔离缓存中创建水电表账户应用。框架依赖只允许经核验的本地包和已声明的外部依赖。不得引用框架或 Trading 项目、导入仓库构建文件，或由脚本复制完整业务示例来替代接入。接入方自己定义账户、流水、租户与数据权限。
- 走一遍建户、充值、重复回调、流水查询和按条件汇总。正常业务用 `IRepository<T,TId>`、`ILinqQuery<T>` 和已有 Builder 即可。复用一份可见范围与条件，覆盖 Page、Slice、流式导出和 SQL 汇总。按稳定次序分页，拒绝未知排序字段。参考 [PaymentReport](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/samples/NexDDD.Samples.Trading/Application/PaymentReport.cs)。
- 至少两个租户，每个租户至少两个账户，覆盖同额、同时间、重复支付编号和受限商户。用显式账户归属校验读取与写入，避免把账户主键等于租户编号作为授权规则。验证没有越权行、跨页重复、漏项或逐行额外查询。批量操作仍不自动发领域事件。
- 先用已有 API，记录业务方实际写了哪些配置、重复查询和定制仓储。普通聚合不增加空仓储接口。仅在多个用例重复且无法靠现有组合消除时，提出最小改动及兼容性测试。

**通过条件**　交付从空目录执行的命令、可运行示例、包来源与版本证据、受限查询和写入反例。接入文档区分框架注册代码与业务必须自行实现的策略。

## M8-03 · 验证同一笔业务在并发和重投下的结果

沿用 PostgreSQL、CAP、RabbitMQ、Redis 与模拟设备。将并发正确性和吞吐测量分开。每个请求使用独立作用域，设置超时、最大重试次数和可复现的数据种子。先从同一时刻释放 8 个并发请求开始，至少覆盖以下场景。

| 场景 | 必须核对的最终结果 |
|---|---|
| 余额 200 元，同支付号同参数并发充值 100 元 | 只有一笔有效新增流水，余额 300 元。处理中或允许重试的请求在核实后重读同一历史回执。独立核对逻辑消息、设备指令、模拟回执、报表各一份，另计传输尝试次数 |
| 同键不同金额或账户同时到达 | 只能有一种参数入账，以实际赢家为准。另一个请求明确冲突，不能取到其他账户的成功回执 |
| 同账户 8 个不同支付号各充值 1 元 | 每笔均成功后余额从 200 变为 208。可重试冲突按契约处理，逐笔核对账务，无静默丢失或重复 |
| 不同租户复用同支付号，设备组暂停而报表组继续 | 两租户独立入账。报表不等设备组恢复，恢复后按业务键逐项核对，无串租户、重复有效指令或漏报 |
| 技术去重记录清理后，原消息与新消息号交错重投 | 依赖持久业务唯一键保证同笔交易的最终效果，重放不重算原始余额，区分多次投递和多次生效 |

**通过条件**　对每个业务键独立断言业务事实，不能仅比较总行数。把意外失败、预期冲突、重试和结果未知分开记录。未知结果先核实，禁止自动重做。

## M8-04 · 补齐设备未回执与人工恢复中断

- 在试点应用中演练指令已落库但模拟设备无回执、迟到回执、重复回执、同键指纹或金额冲突。没有足够证据时保留待核实，禁止凭超时再次充值、重新发出有效指令或直接标记成功。先确认证据来源、原处理者已退出和重投已暂停。
- 在“核实记录已写、尚未更新占位”及“占位已更新、结果审计尚未写入”两处分别中断并重启。以持久核实编号关联租户、业务键、快照、依据、操作者和处理结论。重启后可以补查结果或转明确的人工待处理，不能靠进程内列表恢复，也不能为补审计重新执行业务。
- 用合成身份覆盖同人自审、跨租户核实、过时快照及并发重复核实。对同一有效快照最多接受一次决策，拒绝和冲突可追踪。审批和业务对账策略留在应用层，沿用现有恢复契约。分别测试 [模拟端事实核实](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/tests/NexDDD.Pilot/Meter.cs#L22-L50)与恢复入口。

**通过条件**　记录每个故障点的前后状态、审计、处置依据和最终有效指令数。能明确区分已入账、指令已登记、设备已确认、结果未知。模拟设备结果不得表述为真实设备验证。

## M8-05 · 分段计量、候选验证与交接

1. 保留 M7 原并发 1 的 120 笔口径用于对照。新增并发 1、8、32 的分档测量，按实际资源标注可完成档位。分别测试分散账户和同一热点账户。每档预热后至少三轮，目标每档累计至少 1000 笔完成样本。样本不足时保留数据并注明局限，不能从单一宿主推算线上容量。
2. 分开记录请求到业务提交、实际返回、两组消费落库、模拟回执到达及测试核验耗时。区分业务 SQL、框架与消息处理、后台任务和验证查询。特别标注 [Payments.Notice](https://github.com/xiantaibai/NexDDD/blob/c6ef8a6cbdd9ecb2841f34af5603ba0f408ac59b/v2/tests/NexDDD.Pilot/Payments.cs#L49-L65) 读取 CAP 内容及模拟端核对。不能归因的部分单列。保留端到端分位数，不能用分段 P95 相加推算。报告吞吐、P50/P95/P99、分配量、重试、冲突、未决和错误，并保存原始样本。仅在证据定位到热点后优化，使用相同数据复测。
3. 若框架、模板或其他可交接包的产物改变，先确认版本未占用，再采用新的预发布版本，如 `2.0.0-alpha.3`。用 M7 原始 10 包及其 SHA-256 验证升级与干净安装，核对模板、实际加载版本和来源。未取到原始包时记录待验，不能用重新编译的同版本包代替。若沿用 M7 原包，验证原包消费，不宣称完成新版本升级。已归档版本不可覆盖。
4. 从仓库根目录按适用条件运行以下命令，并把新增检查接入自动验证。SQL Server 仅在隔离环境已有相应许可确认时启用。缺失项保留退出状态和复跑方法。

```bash
python3 v2/eng/verify_matrix.py
python3 v2/eng/test_candidate.py
bash v2/eng/verify.sh
python3 v2/eng/verify_candidate.py
```

## 交付与结论

在 docs/development 下新增 M8-progress.md、M8-acceptance.md、M8-results.json 和接入指南。结果按组列出 M7 保留项、新增项、失败与未执行项。报告代码提交、验证环境、只用包接入的证据、故障时间线、性能样本及复跑方式。仓库只提交脱敏记录和必要脚本，不提交凭据、包缓存、临时数据库或原始大体积日志。

按“开发者可独立接入”“指定组合可隔离试点”“仍需补测”分别下结论。未完成强制验证不得移交新候选包。没有业务目标负载和时延预算时只建立基线。真实渠道、真实设备、生产容量与正式发布均须另行评估。本轮不增加新的第三方 Provider，不把业务审批做进 Core。人大金仓待目标版本、兼容模式、匹配驱动和隔离实例就绪后单独验证。
