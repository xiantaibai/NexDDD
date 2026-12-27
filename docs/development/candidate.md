# 本地候选与接入

[M11 事务和升级验收](M11-acceptance.md) · [alpha.3 包摘要和逐例结果](M11-results.json) · [事件内命令检测](../nexddd-2.0/guide/persistence.md)

[M10 首次接入](M10-start.md) · [档案开发成本对照](M10-cost.md) · [团队试用表](M10-feedback.md)

[M9 候选交接与性能对照](M9-acceptance.md) · [水电表应用与故障回放](M9-water.md) · [M9 逐例结果](M9-results.json)

[从空目录接入 PostgreSQL 水电表](M8-onboarding.md) · [M8 完整验收与性能](M8-acceptance.md) · [结果与摘要](M8-results.json)

当前候选版本 `2.0.0-alpha.3`，本地候选包 10 个。参见[版本](../../v2/Directory.Build.props)、[清单](../../v2/eng/candidate-packages.txt)、[M7 验收](M7-acceptance.md)和[逐包摘要](M7-results.json)。九个运行库和一个模板，按需选择。M8、M9 与 M10 复验沿用已归档版本，不覆盖同版本目录。

## 快速开始

使用完整验证生成的本地候选目录，执行 `sha256sum -c SHA256SUMS` 并对照同次验收记录。M7 的 alpha.2 原包只用于历史接入和升级。使用 .NET 10 SDK，在空目录把 FEED 设为已核验的候选目录绝对路径。仅在允许获取微软官方依赖的环境中执行以下还原，离线时将微软依赖放入独立可信源。模板只运行内存示例。

```bash
export DOTNET_CLI_HOME="$PWD/home" NUGET_PACKAGES="$PWD/cache"
dotnet new install "$FEED/NexDDD.Templates.2.0.0-alpha.3.nupkg"
dotnet new nexddd -n WaterWorks -o WaterWorks
dotnet restore WaterWorks --source "$FEED" --source https://api.nuget.org/v3/index.json
dotnet run --no-restore --project WaterWorks
```

## 从仓库验证

- 无原包时，在仓库根目录运行 `python3 v2/eng/verify_matrix.py`、`python3 v2/eng/test_candidate.py` 和 `bash v2/eng/verify.sh`。最后一项使用临时 Core 和独立缓存。完成构建并具备 Docker 后，`python3 v2/eng/verify_release.py --clean-only` 可单独做全套临时包干净安装。临时产物不作为归档原包。
- 完整验收先把 M7 原包放在 `v2/artifacts/candidate/2.0.0-alpha.2/` 或将 `NEXDDD_HISTORY_FEED` 设为其绝对路径。执行 `python3 v2/eng/verify_candidate.py`。缺件或摘要错误在构建前以状态 2 停止。仅测试环境已确认 SQL Server Developer 许可时设置 `ACCEPT_EULA=Y`，否则该组保留为待验。需要本机 Docker、Bash、Python 3、OpenSSL、.NET 10 SDK 和旧版回调所需的 .NET 8 运行时。
- 历史用例由 [regression.py](../../v2/eng/regression.py) 选择，原包档案由 [candidate_evidence.py](../../v2/eng/candidate_evidence.py) 独立选择。与归档版本相同只验证原包消费。若可交接项目确实变更，必须先使用未占用的预发布版本，验证新源空缓存和保留旧包的升级。完整通过后方可执行 `python3 v2/eng/handoff.py 本轮结果目录` 交接新版本到本机。原包复验与临时包均拒绝交接。不向外部源发包。
- M10 在 M9 的 18 个阶段上增加 registry 和 unique，交接要求全部 20 个阶段成功、无待验项且最终摘要已原子写入。保留原运行目录内的包、清单、阶段输出、计量原件和压缩文件。交接检查会在验收所用的同一 Git 提交上复核受检目录干净、历史与目标接入证据、原始样本和依赖图。变更提交后需在待交接提交重新验收。

## 历史 M5、M6 操作记录

下文保留原批次证据，命令和包数仅对应历史版本。M6 见[历史验收](M6-acceptance.md)。


2026-12-15 在 Linux x64 以 SDK 10.0.405 复验。需要 Bash、Python 3、OpenSSL、Docker 和可还原依赖的网络。旧回调另需 .NET 8 运行时。演练只使用临时容器与合成交易，禁止将脚本指向业务数据库。

## 复验候选

从仓库根目录运行。首条命令也会验证第三方传递依赖与非法领域引用的负例。

```bash
cd v2
bash eng/verify.sh
python3 eng/verify_release.py
(cd artifacts/candidate/2.0.0-alpha.1 && sha256sum -c SHA256SUMS)
bash eng/rehearse-migration.sh
```

[候选清单](../../v2/eng/candidate-packages.txt)有 8 个运行库和 1 个模板，全部版本为 `2.0.0-alpha.1`。脚本比对可打包项目、包标识、版本、框架间依赖、程序集位置及模板配置。通过后在 `v2/artifacts/candidate/2.0.0-alpha.1/` 保存本地包及逐包 SHA-256，均不加入 Git。此次 9 个包校验全部通过。文件哈希用于核对本次产物，重新打包后应使用同批清单。

验证端在仓库外建立新目录、独立包源与空缓存。只复制已还原的外部依赖，禁止从既有缓存带入 NexDDD 包。消费项目不允许 ProjectReference，另查还原后的依赖类型和包路径。

| 验证项目 | 结果 |
|---|---|
| Company.NexDDD.Ids | 仅依赖候选公开 API，生成临时扩展包，不在发布清单中 |
| Basic、Basic.Database | 内存创建和查询成功，PostgreSQL 增删改查、分页和汇总通过 |
| Trading | 在另一隔离 PostgreSQL 运行充值、扣费和重放，余额 220，原充值回执 300，流水 2 笔 |
| WaterWorks | 安装本地模板后用 `dotnet new nexddd -n WaterWorks -o WaterWorks` 生成、还原、构建并运行 |
| Combined | 同时引用全部 8 个库，验证还原、构建和启动。消息与事务另见[真实组合验证](messaging.md) |

## 回退路径

[演练脚本](../../v2/eng/rehearse-migration.sh)分别构建使用仓库 1.x Core 和 MediatR 的 .NET 8 旧回调以及 .NET 10 新入口。两个进程不共享程序集。在 PostgreSQL 17.12 以单租户写入权行和事务行锁串行切换，CAP、RabbitMQ 和 Redis 使用独立的临时环境。

1. 先在旧入口核实历史记录。流水缺失返回“待核实”。将写入权从 legacy 置为 paused，确认回调返回“已暂停”，记录切换水位 0。
2. 仅允许 v2 写入，旧入口仍暂停。余额从 200 到 300，重复请求返回相同回执。等待消费，暂停新入口，水位记为 1。
3. 对账账户版本 2、金额 100、余额 300。流水、幂等完成记录、关键审计、CAP 发布记录、设备指令、报表各 1 条，设备和报表业务键一致。存在差异时保持暂停并人工核实。
4. 恢复 legacy。两个迟到回调均返回原回执 300.00，金额改成 101 时返回“参数冲突”。验证新入口发起另一笔交易被拒绝。再次对账，结果相同。

这是兼容回调演练。旧入口只按租户、渠道、商户和支付号查证并核实账户、金额和方向。未演练旧系统全量数据转换或恢复所有旧写入业务。实际迁移前须针对目标系统核实唯一约束、历史流水、未决占位、在途消息及新旧标识映射，保留兼容读取能力。回退保留已提交交易及待发记录，不可仅回滚应用或用旧快照覆盖账务。详见[迁移方案](../nexddd-2.0/docs/NexDDD-1.x-to-2.0-重构迁移方案.md)。

## M6 从本地候选包运行五种组合

在 v2 目录执行 `bash eng/verify.sh`，再执行 `python3 eng/verify_release.py`。第二步需要本机 Docker。脚本对每个入口在仓库外还原、检查实际依赖图、编译和运行，使用新的本地源和包缓存，不引入源码项目。交易业务程序集和自定义标识包仅进入临时源。

|所选能力|对应入口|运行结果应可核对|
|---|---|---|
|仅 Core|模板生成的 WaterWorks|创建商品并按标识查询，使用官方 DI|
|Core + EF Core|NexDDD.Samples.Basic.Database|商品增删改查及汇总|
|EF Core + 数据库幂等|NexDDD.Samples.Trading|两笔流水，最终余额 220，重放返回 300|
|EF Core + CAP|NexDDD.Samples.Trading.Messaging 的 PublisherOnly 构建|同事务登记并从 RabbitMQ 收到消息，依赖图不含 Redis Provider|
|EF Core + CAP + Redis|同一示例默认构建，加 --groups|设备和报表两组各登记一条业务事实|

源码调试可在 v2 执行以下命令。正式引用候选包的方式由上述脚本完整演示。

```bash
bash eng/with-database.sh postgres dotnet run --no-build -c Release --project samples/NexDDD.Samples.Basic.Database
bash eng/with-database.sh postgres dotnet run --no-build -c Release --project samples/NexDDD.Samples.Trading
bash eng/with-messaging.sh dotnet run -c Release --project samples/NexDDD.Samples.Trading.Messaging -p:PublisherOnly=true
bash eng/with-messaging.sh bash eng/with-redis.sh dotnet run -c Release --project samples/NexDDD.Samples.Trading.Messaging -- --groups
```

### 注册顺序与启动检查

```csharp
services.AddNexDDD().AddValidation()
    .AddEntityFrameworkCore<TradingContext>(configure)
    .AddDatabaseIdempotency().AddIdempotencyPolicy<PostPayment, PaymentPolicy>();
```

设计稿中的方法是草案。可编译的完整注册见 [TradingContext.cs](../../v2/samples/NexDDD.Samples.Trading/Infrastructure/TradingContext.cs) 和 [ConsumerHost.cs](../../v2/samples/NexDDD.Samples.Trading.Messaging/ConsumerHost.cs)。保留原先在 EF 前配置幂等与命令锁的写法。EF 先登记时，后加的标准保护行为在注册集合中插入到工作单元之前，幂等包围命令锁。AddRedisLock 登记锁实现，可在 AddCommandLock 前后调用。自定义行为相对顺序保持不变。AddValidation 应在标准保护行为和工作单元之前。命令授权始终在管线外先执行。

在最终宿主调用 `host.Services.ValidateNexDDD()`，控制台可用 `provider.ValidateNexDDD()`。启用官方 ValidateScopes、ValidateOnBuild 检查构造器及作用域。启动检查不创建临时容器，不打开数据库。动态策略选择的名称需在登记时显式 RequireProvider，运行时找不到名称也会失败。每个宿主只登记一个默认写上下文，配置为 Scoped。
