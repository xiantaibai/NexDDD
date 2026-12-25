# Core 中文学习注释

2026-12-24 · DOC-01 · 基线 `e0ab9b9` · 本地分支 `develop-2.0`

本次按用户要求，把所有手写类型与方法的中文学习注释要求写入根目录 [AGENTS.md](../../AGENTS.md)，先完成 `v2/src/NexDDD.Core`。保留 1.x 对照代码。开始时已有的两个样例 `Properties/` 未跟踪目录未修改。

## 任务表

| 项目 | 完成标准 | 状态 |
|---|---|---|
| 规范 | 类型、全部访问级别的方法、构造、显式接口实现及局部函数都有明确注释要求 | 已完成 |
| Core 源码 | 30 个源码文件的类型职责、方法行为、参数、返回值、公开属性和枚举含义均有中文说明 | 已完成 |
| 学习入口 | Core README 给出目录阅读顺序、典型命令路径及事务与消息边界 | 已完成 |
| 自动检查 | Roslyn 检查源码节点及 XML 正文，验证缺少私有方法、构造、主构造参数、返回值等反例确实被拒绝 | 已完成 |
| 完整验证 | 构建、测试、包依赖及公开契约检查、Basic 独立包消费 | 已完成；外部基础设施用例按环境跳过，见下表 |

## 注释范围与行为核对

覆盖 159 个类型与委托声明、174 个方法、7 个显式构造函数、2 个局部函数、67 个属性和 28 个枚举成员，共 437 个源码声明。主构造函数参数通过所属类型的 XML 文档说明，隐式成员由编译器生成。类型及方法注释分别解释职责和执行过程，关键流程补充行注释：

- 管线反向组合与按注册顺序进入，授权先于回执读取。
- 领域事件批次移交、后续事件发现、循环上限和失败后队列清理。
- 嵌套工作单元仅可回滚、提前保存与最终提交、并发冲突的回滚证据。
- 幂等所有权、同事务完成、独立标记失败和提交结果未知的核实。
- 失锁取消及提交否决、消费事务中租约保持到事务结束。
- 消息发布时冻结载荷、消费可信身份建立、去重与确认时机。

移除 Core 项目的 `CS1591` 屏蔽，保持生成 XML 文档并由现有 warnings-as-errors 检查公开成员。新增 [CommentCoverageTests](../../v2/tests/NexDDD.Architecture.Tests/CommentCoverageTests.cs) 检查非公开声明、参数及返回值的中文文档。检查能发现缺失和非中文正文，注释准确性仍需人工结合实现审查。

用 Roslyn 比较本次 Core 源码和 `HEAD` 的全部非注释语法标记，30/30 一致；生产代码的签名、执行语句和默认值没有改变。Core 的工程配置仅收紧公开 XML 文档检查。

## 验证环境与修复记录

本机原有 SDK 为 10.0.302，缺少仓库指定的 10.0.405；Python 命令指向未安装的系统商店别名。将微软官方 SDK 10.0.405 与 Python 官方便携包 3.14.11 下载到忽略的 `artifacts/`，校验官方下载摘要，仅为本次进程设置 PATH、DOTNET_ROOT、PYTHONUTF8。未修改系统工具配置。

首次完整验证有三类真实阻塞，保留了失败证据，未修改历史预期结果或删减断言：

1. Bash 继承的 Git 配置变量不完整，读取 HEAD 失败；本次验证进程设置 `GIT_CONFIG_COUNT=0` 后继续。
2. 历史指南 `M8-onboarding.md` 被 Windows 检出为 CRLF，原始字节摘要与归档值不同。去除 CRLF 后的摘要与原期望完全一致。仅在 `.gitattributes` 固定该文件为 LF，保留指南内容与历史摘要；交接工具 29 项随后通过。
3. `DomainCompilesWithOnlyTheBaseClassLibrary` 将 Windows 运行时中的原生 DLL 传给 Roslyn，产生 `CS0009`。改为只收集具有程序集元数据的运行时文件，继续使用原领域编译断言与越界负例核验，没有放宽依赖允许清单。

## 命令与结果

工具路径通过当前进程环境选择，以下命令在仓库根目录执行。

| 命令 | 结果 |
|---|---|
| `dotnet restore v2/NexDDD.slnx -m:1 --configfile v2/NuGet.config` | 退出 0 |
| `dotnet build v2/src/NexDDD.Core/NexDDD.Core.csproj -c Release --no-restore` | 退出 0，0 警告、0 错误 |
| `dotnet test v2/tests/NexDDD.Architecture.Tests -c Release --no-restore --filter FullyQualifiedName~CommentCoverageTests` | 18 通过、0 失败、0 跳过 |
| `dotnet build v2/NexDDD.slnx -m:1 -c Release --no-restore` | 退出 0，0 警告、0 错误 |
| `bash v2/eng/verify.sh` | 退出 0；构建 0 警告、0 错误；Python 29 通过；.NET 76 通过、0 失败、36 跳过；Core 依赖图及公开边界、Basic 独立包消费通过 |
| 最终措辞复核后再次执行 `dotnet test v2/tests/NexDDD.Architecture.Tests -c Release --no-restore` | 退出 0，31 通过、0 失败、0 跳过，重新编译后的 Core 及全部架构检查通过 |
| Roslyn 对比 Core 源码与 `HEAD` 的非注释语法标记；`git diff --check` | 30 个源码文件全部一致；差异格式检查通过 |

最终完整验证中的 .NET 分组为：架构 31/31（包含注释检查 18 项）、Core 23/23、数据库离线 6 通过及 27 跳过、消息离线 8 通过及 2 跳过、Redis 7 跳过、Snowflake 6/6、Web 2/2。跳过项需要各自的真实隔离环境，本轮未执行。Basic 实际完成商品创建与查询、外部标识包替换与命名隔离及嵌套输入字段验证。临时打包的示例扩展包提示缺少自述文件，不影响测试；未将该提示描述为编译警告。

本地详细日志保存在忽略的 `artifacts/core-comments-*.log`，测试 TRX 位于 `v2/artifacts/tests/`。本轮不连接真实数据库、Redis 或消息组件；需要外部隔离环境的测试须单独列出跳过数，不能引用历史验收当作本轮实测。未推送、合并或发布包。
