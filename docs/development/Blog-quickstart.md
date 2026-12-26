# DOC-03 · 博客快速开始与验证记录

2026-12-25，基线 `3409b17`。沿用 [1.x 创建博客](../02-getting-started.md)的业务例子与章节顺序。先用同一进程内的领域事件生成查询快照，再把同一用例迁移到 EF Core。旧版代码保留，框架公开接口和包依赖未调整。

## 任务表

| 任务 | 验收方法 | 结果 |
|---|---|---|
| 首次运行 | 从首页、旧版文档或 2.0 目录进入[快速开始](../nexddd-2.0/guide/02-getting-started.md)，按文档发送两次请求 | PowerShell 7 和 Git Bash 均能根据新 ID 查回去除首尾空格的名称 |
| 从空项目开发 | 依次复制 8 段 C# 到 4 个文件，核对注册、命令、聚合、事件、查询和路由 | Release 编译通过，0 警告、0 错误，回环 HTTP 实测通过 |
| 保留可运行示例 | 将 [Blog.Api](../../v2/samples/NexDDD.Samples.Blog.Api/) 纳入解决方案，通过[端到端测试](../../v2/tests/NexDDD.Web.Tests/BlogQuickstartTests.cs)核对读写及错误协议 | POST、GET 均为 200。空名称 400，保留短码 422，资源不存在 404 |
| 进阶路线 | 分别编译[数据库、幂等与锁](../nexddd-2.0/guide/blog-persistence.md)三个阶段，核对管线和 SQL | 三种配置编译及离线模型检查通过。真实服务未运行 |
| 入口与回归 | 核对教程链接、中文注释、包边界和 Basic | 见下表 |

## 命令与证据

Windows，.NET SDK 10.0.405。除统一验证外，.NET 命令在 `v2` 下执行。教程示例默认使用本机端口 5189，自动测试使用随机回环端口。

| 命令或检查 | 实测结果 |
|---|---|
| `dotnet test tests/NexDDD.Web.Tests -m:1 -c Release` | 3 项通过，含 2 项原有商品测试及 1 项博客测试 |
| `dotnet new web -n BlogDemo -o artifacts/doc03-quickstart/BlogDemo -f net10.0 --no-restore`，添加 `src/NexDDD.Web/NexDDD.Web.csproj` 引用，提取教程代码后执行 `dotnet build artifacts/doc03-quickstart/BlogDemo -c Release -m:1` | 使用独立练习目录，避免占用读者的 `artifacts/BlogDemo`。从构建产物启动，PowerShell、Bash 均读回“开发笔记”和 `dev-notes`。PowerShell 另核对 `Input.Invalid`、`Name`。检查后已结束进程 |
| `dotnet build artifacts/Doc03Database1 -c Release -m:1`，再分别对 `Doc03Database2`、`Doc03Database3` 运行同一命令 | 三个目录依次加入 PostgreSQL 仓储、数据库幂等和 Redis 锁，均编译成功 |
| 临时副本调用 `ValidateNexDDD()`、`GenerateCreateScript()` 和 `ToQueryString()` | 校验配置、短码唯一索引和查询翻译，后两种配置出现 `NexExecutions` 表。初次离线检查的临时代码编译失败，调整退出分支后全部通过。未连接数据库或 Redis |
| `python eng/regression.py`，另调用 `CommentCoverageTests.Inspect` | 使用指南及教程链接通过，4 个示例源文件和 1 个新增测试文件均通过中文注释检查 |
| 从仓库根目录运行 `bash v2/eng/verify.sh` | 退出 0，构建 0 警告、0 错误。Python 29 项通过，.NET 87 项通过、0 失败、36 项跳过。Inventory、Core 依赖和公开契约、隔离包及 Basic 消费均通过 |

.NET 通过项按项目为架构 31、Core 33、数据库离线 6、消息离线 8、Snowflake 6、Web 3。跳过数据库 27、消息 2、Redis 7。本机没有隔离脚本要求的 Docker 套接字，未实测博客的数据库提交、幂等重试和 Redis 锁竞争。相关 HTTP 响应在进阶篇标为预期结果。完整日志保存在本机忽略目录 `artifacts/doc03-verify.log`，TRX 位于 `v2/artifacts/tests/`。
