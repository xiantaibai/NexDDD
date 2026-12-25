# 2.0 框架使用指南和示例验证

2026-12-24 · DOC-02 · `develop-2.0` · 基线 `e0ab9b9`

## 任务表

| 任务 | 完成标准 | 状态与证据 |
|---|---|---|
| 使用入口 | 从首页找到源码运行步骤、独立应用引用方式和示例清单 | 已完成，[2.0 使用指南](../../v2/README.md) |
| 命令、查询、领域事件 | 不依赖数据库，验证领用成功、字段错误、余量不足及失败后状态 | 已完成，[教程](../nexddd-2.0/guide/inventory.md)和[可执行断言](../../v2/samples/NexDDD.Samples.Inventory/Program.cs) |
| Web 请求 | PowerShell 7 和 Bash 均可复现创建、查询、400 和 404 | 已完成，[商品 API](../nexddd-2.0/guide/web.md) |
| 持久化与幂等 | 区分直接调用仓储和命令工作单元，列出隔离脚本与预期结果 | [文档](../nexddd-2.0/guide/persistence.md)完成，已核对源码并编译，未启动 PostgreSQL |
| 自动回归 | 教程链接失效或领用结果不符时，常规验证失败 | 已完成，[链接检查](../../v2/eng/regression.py)和[统一验证脚本](../../v2/eng/verify.sh) |

新增 Inventory 保持为独立控制台项目，便于读者只引用 Core 与微软 DI 就能练习。Basic 原有的外部标识包示例和候选包验证保留。未更改 Core 实现、预览版本或打包清单。设计依据见 [ADR 0004](../nexddd-2.0/docs/adr/0004-dispatch-and-pipelines.md)、[ADR 0006](../nexddd-2.0/docs/adr/0006-repository-behaviors.md) 和 [ADR 0015](../nexddd-2.0/docs/adr/0015-version-and-delivery.md)。

## 本轮验证

Windows，.NET SDK 10.0.405，Git Bash，Python 3.14.11。前两条控制台命令在 `v2` 下运行，统一验证在仓库根目录运行。结果来自包含已有本地修改的工作区。

| 命令或检查 | 结果 |
|---|---|
| `dotnet run --project samples/NexDDD.Samples.Inventory -c Release` | 退出 0。期初 10，扣减 3 后余 7。零数量错误字段为 `Quantity`，领用 8 只得到 `Stock.Insufficient`，最后仍可用 7、累计 3 |
| `dotnet run --project samples/NexDDD.Samples.MeterIds -c Release --no-build` 和 Basic 同配置运行 | 两个长整型标识不同。Basic 创建并查询水表，报告 `Name` 和 `Items[1].Amount` |
| 按领用教程在仓库外执行 `dotnet new console`、引用 Core、复制示例源码并运行 | 临时项目输出与仓库一致。追加练习后再运行，得到可用 0、累计 10 |
| 使用本机 Basic.Api 的 Release 程序集和教程中的 PowerShell 与 curl 请求 | 创建得到 GUID，按标识查询得到水表。400 返回 `Input.Invalid` 与 `Items[0].Amount`，404 返回 `Resource.Missing`。测试结束后已停止服务 |
| `bash v2/eng/verify.sh` | 退出 0。构建 0 警告、0 错误，Python 29 通过，Inventory 断言通过，.NET 76 通过、0 失败、36 跳过。Core 公开边界、包依赖图、Basic 独立包消费通过 |
| 文档和注释复核 | 用 `check_docs` 分别对使用指南和三篇教程在内存中注入无效链接，四次均拒绝。调用现有 `CommentCoverageTests.Inspect` 核对新增四个 C# 文件，中文类型、成员、参数和返回值说明均通过 |

常规测试通过数为架构 31、Core 23、数据库离线 6、消息离线 8、Snowflake 6、Web 2。跳过数据库 27、消息 2、Redis 7。本机未提供隔离脚本使用的 `/var/run/docker.sock`，未运行真实数据库、Redis 或消息服务。示例扩展包 `Company.NexDDD.Ids` 临时打包时提示缺少自述文件。最终验证输出保存在本机忽略目录 `artifacts/usage-final-verify.log`。

## 复验中发现的问题

- 沙箱限制了 NuGet 元数据、.NET 模板缓存、回环 HTTP、Git Bash 和 Python 临时目录。使用获准的本机环境复验，保留原有依赖审计和测试断言。
- 首次试验空项目时，模板初始化失败，切换目录后续操作未停止。核对并清理了误复制到根目录的示例副本。最终命令改用明确的新项目路径和 `&&`，不切换当前目录。
- Git Bash 直接传入中文 JSON 的首次创建请求返回 400。改用 JSON Unicode 转义后，查询正确返回中文，字段错误与资源不存在均符合预期。
