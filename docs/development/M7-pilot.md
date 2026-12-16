# M7 接入与演练指南

## 消费事务与默认幂等存储

每个宿主建好容器后、开启监听前调用 `host.Services.ValidateNexDDD()`。订阅设置 `deduplicate: true` 时使用默认存储。事务消费选择 `AddDatabaseIdempotency()`，并保证与业务共用当前写上下文。非事务消费选择 `AddRedisIdempotency()`，外部副作用仍需业务去重和核实。命名实现只供明确选择该名称的策略使用。关闭去重时不检查存储能力。对同一宿主混合两种需要去重的消费事务模式，请拆分宿主。

通过类型注册、能力固定的扩展可在实现类上使用 `[StoreTransaction(true)]` 或 `[StoreTransaction(false)]`，声明必须和实例的 `Transactional` 一致。未声明的实现、工厂或动态能力仍兼容原入口，启动阶段只核对存在性，消费时在占位前再次核实实际能力。动态错配仍返回可重试失败，需要监控和纠正配置。配置校验不会构造租户上下文、业务处理器或建立 Redis 连接。

## 候选包升级与交接

版本取自 `v2/Directory.Build.props`。模板只在打包时把构建版本写入中间副本，生成项目精确引用同版 Core。业务应用可查 `obj/project.assets.json`、包缓存中的 `.nupkg.metadata` 及程序集的 `AssemblyInformationalVersion`。同名同版本包字节不同不能证明 API 改变，但必须阻止混用。

1. 在 `v2/artifacts/candidate/2.0.0-alpha.1/` 保留与 M6 逐包摘要一致的九个历史包，也可通过 `NEXDDD_HISTORY_FEED` 指向该目录的绝对路径。缺失旧档时从原团队归档恢复，重新打包无法作为原产物证据。
2. 在仓库根目录执行 `bash v2/eng/verify.sh` 和 `python3 v2/eng/verify_release.py`。默认只在临时目录打包，指定 `--run 新目录` 可保留本次包、清单和解析记录。验证端只使用本地源。先空缓存安装并运行示例，再预热旧版运行库和模板，移除旧模板注册以避免同名冲突，保留历史 NuGet 缓存重新还原并核对每个框架包的来源和摘要。业务项目不使用源码引用。
3. 完整验收执行 `python3 v2/eng/verify_candidate.py`。使用脚本输出的本轮结果目录，核对 `summary.json`、`packages/packages.json` 和 `packages/SHA256SUMS`。SQL Server 需要已有测试许可确认。通过后才可在本机执行 `python3 v2/eng/handoff.py 本轮结果目录`，交接到 `v2/artifacts/candidate/版本/`。已有目录逐文件一致时可重复执行，任何变化都须新版本重新验证。以上步骤均不向远端发布。
