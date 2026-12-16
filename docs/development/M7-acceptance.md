# NexDDD 2.0 M7 验收记录

## 开发前基线

复验对象为 `develop-2.0` 上的 `33789f6`，使用 .NET SDK 10.0.405。以下结果只描述改动前状态。M7 各项功能尚未验收，进度见 [M7 开发进度](M7-progress.md)。

在仓库根目录运行以下命令，测试输出使用新建目录，避免旧 TRX 影响本轮计数。

```bash
python3 v2/eng/verify_matrix.py
NEXDDD_TEST_RESULTS="$(mktemp -d)" bash v2/eng/verify.sh
```

### 复验结果

- 决策与任务映射校验通过。Release 编译为 0 警告、0 错误。
- 六个测试项目的 TRX 共 80 项，45 项通过、0 项失败、35 项未执行。按测试名称及状态逐项比对，与 [M6 逐例结果](M6-results.json) 的 `base` 组完全一致。
- 通过项包括架构 12 项、Core 23 项、数据库 6 项、消息 2 项、Web 2 项。本轮未启动外部服务，未执行的 35 项包括数据库 26 项、Redis 7 项及 CAP 2 项。
- Core 解析出的直接和传递依赖合计仅有 `Microsoft.Extensions.DependencyInjection.Abstractions` 和 `Microsoft.Extensions.Logging.Abstractions`，版本均为 10.0.0。公开契约、Core 本地打包、独立安装、自定义标识包和 Basic 样例验证通过。未发布 NuGet 包。

## 历史验收证据

M5、M6 各有独立报告和逐例结果。以下为本次开发起点的文件摘要，可用于后续复核。

|文件|SHA-256|
|---|---|
|[M5 报告](acceptance.md)|`a195c3e024735fcf7bdc44661f7b8faada94cc38d59e4e6e8a8544388a29abdc`|
|[M5 逐例结果](acceptance-results.json)|`269e0e1978099f82e33c311e1a8523204d74590312d0732a7b9a2101c6992f67`|
|[M6 报告](M6-acceptance.md)|`feea30ccf621d46ce2b966d279f7fd119c13c80084a95e7ebfffec280aa833d6`|
|[M6 逐例结果](M6-results.json)|`af65adaff83660b96f39ddac0f270ce43f716e2b83628e1d3cd3e452cc037abb`|
