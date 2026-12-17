# M9 开发及复验进度

在 develop-2.0 由 df853c1 快进至 6e26f5d，仅新增[任务单](NexDDD-M9-Codex任务单.md)。工作区初始干净。已复核 AGENTS、CONTEXT、PLAN、相关 ADR 和 M8 证据。历史包仍取 M7 原始 10 包。M8 六组用例为回归基线，M5 到 M8 记录保持原样。

## M9-01 交接完整性

- 首次 `python3 v2/eng/test_candidate.py` 在真实 handoff 入口使用临时合成清单，替换最终复制动作。16 个测试中报告 10 次失败，含 4 个阶段各自缺失仍被放行、中断或缺摘要仍放行、错误无法定位到阶段。全程未交接真实包。
- 验收启动先保存 complete=false，临时文件写完后原子替换。验收结束和交接前共用 acceptance.py 再检查必验阶段、状态类型、干净 HEAD、分组回归、原始计量及压缩档案、阶段结果文件、两种接入来源、包图与逐包摘要。原始包、临时包拒绝交接。仅合成升级正例进入被拦截的复制步骤。沿用同内容可重入和同版本异物保护。升级时独立回放历史及目标两个版本，指定原版时只回放一次。历史指南未改。
- 取回 M8 原始 `metrics.json.gz`，压缩字节 SHA-256 为 `e2ef184856647b075e92a012b99937ecbbedaeb9a9c83291a1f231abe82c4544`。先与归档记录核对，再解压至临时目录调用 verify_metrics.summarize，完整摘要匹配，未用新跑数据替代历史证据。
- 复测 `bash v2/eng/verify.sh` 零构建错误，常规 58 通过、36 分环境，契约检查和 Basic 成功。审查增加原子写中断及压缩文件破损，`python3 v2/eng/test_candidate.py` 20/20。指定已归档包目录运行 `python3 v2/eng/verify_onboarding.py`，两项实际加载版本均为 2.0.0-alpha.2。未产生新版本，真实跨版升级不适用。
