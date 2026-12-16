# NexDDD 2.0 M8 开发进度

在 `develop-2.0` 执行 [M8 任务单](NexDDD-M8-Codex任务单.md)。复核 `git diff --stat c6ef8a6 origin/develop-2.0`，远端 `1e7f1b4` 仅新增任务单。初始工作区干净，M7 的 `dfc04de` 与 `c6ef8a6` 之间无 v2 改动。已核验原包摘要，M7 的 10 个包与 M6 的 9 个包分别匹配。历史证据独立保留。

## M8-01 回归基线与接入入口

- 先将原比对片段原样提取为可测试函数，`python3 v2/eng/test_candidate.py` 首轮 5 个反例或对齐测试失败。只在内存副本删除常规、三库四个分组的升级测试，旧逻辑仍接受并报告新增 13 项。原首页版本也触发新检查。
- 改为比对 M7 六组用例全名和状态。仅许可未确认的 SQL Server 可显式待验，仍以状态 2 退出。用例基线和验包档案分开配置。首页、现行指南、清单和版本建立联检。按归档版本消费原包时不把本轮源码误作产包来源，不执行同版本升级或交接。
- 审查补充缺整组、缺原包、现行链接损坏的反例。复跑 `python3 v2/eng/test_candidate.py` 8/8，`python3 v2/eng/verify_matrix.py` 通过，`bash v2/eng/verify.sh` Release 零警告错误、58 通过、36 分环境。以不存在的 NEXDDD_HISTORY_FEED 启动完整验收，在构建前明确报缺件并返回 2。临时安装命令见[当前操作指南](candidate.md)。
