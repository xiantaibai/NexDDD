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

## 分项复验

- M7-01 先在基线复现两种错配，再运行常规验证及真实 CAP 组合。6 个新增启动检查全部通过，首次 Begin 失败、第二次成功、第三次已处理、组间隔离和同键唯一指令也通过，保留连续两次失败的原测试。
- M7-02 初次独立验证使用九个临时包，空缓存和带 M6 原包的缓存均可解析目标版本。移除重复模板注册后另行复验。最终交接批次以 M7 全部代码完成后的记录为准。
- M7-03 三个实例均从七条 M5 实际持久值升级。切换异常后能恢复原表，包含原偏移。新表产生业务变化后回退被拒。下表小数表示同一初始整秒后的秒数，输入时区为 UTC+8。SQL Server 另从 UTC+8 转换到 UTC，其他两库旧程序读回的是 UTC。

|引擎|输入 .1234567 旧读值 → 新读值|输入 .9999999 旧读值 → 新读值|
|---|---|---|
|PostgreSQL|.123456 → .123456|.999999 → .999999|
|SQL Server|.1234567 → .123456|.9999999 → .999999|
|MySQL|.000000 → .000000|下一整秒 → 下一整秒|
