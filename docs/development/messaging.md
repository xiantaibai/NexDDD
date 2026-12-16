# CAP 事务和投递复验

本地组合使用 PostgreSQL 17.12、Npgsql、CAP 10.1.0 PostgreSQL 存储与 RabbitMQ 4.4.2。只对这组驱动、存储和传输声明验证结果。单库项目无需装 CAP。

在 v2 执行以下命令。脚本创建绑定到本机动态端口的临时服务，结束时自动停止。不复用业务库、生产凭据或外部设备。

```bash
dotnet restore NexDDD.slnx -m:1
dotnet build NexDDD.slnx -m:1 -c Release --no-restore
bash eng/with-messaging.sh dotnet run -c Release --no-build --project samples/NexDDD.Samples.Trading.Messaging
bash eng/with-messaging.sh
```

## 发布方

- 在应用层显式选择需要对外发布的事实，使用 EventContract 声明名称与正整数版本。传入 UTC 事实时间，自定义逻辑 MessageId 或使用框架生成值。名称和版本组成主题，支付号仅作为业务标识。信封保存业务快照、来源、租户、关联号及可选的 W3C 追踪信息。
- 先通过 AddCap 配置宿主的存储和传输，再登记 AddIntegrationEvents、AddCapTransport 和 AddCapPostgresTransaction。ValidateNexDDD 检查登记情况。事务适配仅支持配置与实际业务库一致的 PostgreSQL 连接字符串。运行时检查实际事务，拒绝未绑定或不匹配的库。
- PublishAsync 在事务内先暂存，最外层提交前才把快照登记到 CAP。适配器把已有 NpgsqlTransaction 交给 CAP，EF 保持提交权。仅在确认提交后唤醒内存调度，进程退出或提交确认丢失时依赖 CAP 恢复已提交的记录。未确认成功时不能声称下游已处理。
- 无工作单元时由 CAP 独立登记。PublishNowAsync 显式走独立路径，即使外层回滚也可能已经投递。不会把缺少事务适配的请求自动改为即时发送。
- 示例缩短了 CAP 重试窗口，用来复验恢复路径。生产环境需根据最长处理时长、时钟误差和重复处理成本设置。消息不应包含连接信息或凭据。

## 故障注入

PublicationTests 在相同隔离组合中执行 T04、T07、T09、T12。提前保存时确认业务凭证存在于事务内，内层失败后查验业务、审计、完成记录和 CAP 已全部撤销。拒绝关键凭证插入前用同一个数据库事务核对已登记消息。单独用测试库约束拒绝 CAP 的插入。普通审计失败时通过实际 RabbitMQ 消费者核对到账明细、审计和消息时刻。

T09 启动单独的示例进程，在 EF 提交通知里以退出码 72 停止，绕过进程内的投递唤醒。随后读取 CAP 待发内容，重启宿主，用接收端观察到的信封核对原消息号、原始时刻和数据快照，再从新上下文复核明细、余额和关键凭证。

## 消费方

```bash
bash eng/with-messaging.sh bash eng/with-redis.sh dotnet run -c Release --no-build --project samples/NexDDD.Samples.Trading.Messaging -- --groups
```

消费示例通过专用交换机接收到账信封。生产部署必须用消息服务访问策略限制发布身份，宿主还须校验来源、组与目标租户。示例仅为隔离服务演示授权映射。业务依赖在进入可信主体及租户后创建，退出时恢复原作用域。

消费组与名称、版本一同确定逻辑入口。默认消费工作单元在业务处理完成后统一提交，显式关闭时失去本地事务保护。消息去重按组、来源、租户和消息号组织，指纹冲突不能覆盖原结果。示例启用同事务存储，处理超时一分钟后要求核实，完成记录保留七天。设备组额外启用命令幂等和账户锁，命令返回后锁仍覆盖外层事务。业务唯一键包含渠道、商户和支付号，保留期后仍以实际指令核对。

CAP 只接收成功或失败两类信号。适配器将取消和其他未确认结果转为带分类的异常，避免当作正常返回。提交结果未知时不释放占位，重投只能在确认完成记录后返回已处理。永久失败在本适配器也走 CAP 的有限次重试，重试耗尽以 IDeliveryFailureSink 通知。通知只提供组件记录号、主题、方向与组，调查人员从授权的 CAP 管理入口核对详情。

ConsumptionTests 首轮在队列尚未确认就绪时未观察到消费。复验把两个队列的 ConsumerCount 作为启动条件，之后在交易示例入口也增加相同检查。T10 在设备组处理成功后、CAP 收到返回前抛出异常，并以新消息号再发同一笔付款。T11 在真实事务提前保存后取消，暂停下一次重试并核对设备组没有成功接收记录、设备表无遗留指令，再放行重试。另在提交后注入确认丢失，核对 UnknownOutcome 之后依据数据库结果进入 AlreadyProcessed。未获授权的来源还要触发重试耗尽通知。验证覆盖 Redis 持锁到内部命令返回之后。

## M6 消费占位与人工恢复

沿用原 AddConsumer 重载时，事务默认开启、消息去重须主动开启。推荐给有业务效果的入口显式设置 deduplicate。处理期限是进入核实的阈值，不能证明进程已经退出。处理器须响应传入的取消令牌。不同消费组独立配置。

```csharp
builder.AddConsumer<PaymentNotice, DeviceHandler>("device",
    new ConsumerOptions { ProcessingTimeout = TimeSpan.FromMinutes(2), CompletedRetention = TimeSpan.FromDays(14) },
    deduplicate: true, protectCommands: true);
```

开始事务失败、业务管线前取消、确认回滚会用不可取消的清理令牌按本次所有者释放。仍在执行返回 RetryableFailure，超时返回 UnknownOutcome。非法信封、授权拒绝、指纹冲突返回 PermanentFailure。未确认回滚、提交确认丢失、非事务管线启动后失败均按 UnknownOutcome 处置。CAP 重投先读去重状态。未启用去重的入口必须自行实施持久化业务防重，外部副作用不能靠数据库回滚撤销。

1. 在受控运维环境从 CAP 记录取回原信封，核验来源、消费组和租户，暂停原执行者及竞争重投。在相同已授权分区、相同存储中检查记录。单应用分区为 `single`，多租户使用 IOperationScope.Key。
2. 检查原交易流水、指令及外部回执。未决时不要操作。确认旧进程已停止且无在途提交后，经授权记录复核依据，再对读取的原始快照执行下列步骤。不得把该接口直接暴露给客户端。
3. 已经产生效果选 Applied，核实无效果选 NoEffect。返回 false 表示快照变化、未超时或已经完成，重新检查。恢复动作失败也须重新读取。保留原 MessageId 重投。长期去重靠业务唯一键。

```csharp
var store = services.GetProvider<IIdempotencyStore>();
var snapshot = await store.InspectAsync(ConsumptionKey.Create(group, partition, envelope), ct);
if (snapshot is { Completed: false } && store is IIdempotencyRecovery recovery)
{
    bool changed = await recovery.ResolveAsync(snapshot, verifiedOutcome, TimeSpan.FromDays(7), ct);
    if (!changed) throw new InvalidOperationException("请重新核实消费占位。");
}
```

数据库恢复在独立作用域比较快照。Redis 通过 Lua 原子检查并更新或删除。Redis 无法与数据库共享本地提交，丢失 Redis 数据、未启用去重或超过保留期时仍需核对业务凭证。

### 既有表升级

原模型使用驱动默认的 DateTimeOffset 映射。MySQL 8.4 与 MySql.EntityFrameworkCore 10.0.12 实测会把毫秒取整到秒，仅配置精度还会令条件接管匹配不到原记录。M6 为 NexExecutions.Until 显式设置 UTC 值转换和六位小数精度，Core 契约仍为 DateTimeOffset。上线前暂停写入、备份并用对应驱动生成和复核迁移。MySQL 检查 datetime(6)，SQL Server 注意 datetimeoffset 转 datetime2(6) 前先归一到 UTC，PostgreSQL 检查带时区时间戳的精度。按原始键、执行者、状态和同一 UTC 时刻抽验，保留原表备份供回退。旧值已丢失的精度无法还原。当前自动化覆盖新建库，不代表存量表迁移已演练。

## M6 CAP 路由核验

示例将对外契约、主题和组放在 `PaymentRoutes`。业务处理器仍使用 `AddConsumer`，CAP 消费宿主增加一次 `AddCapRoutes<Routes>()` 即可登记桥接类，避免额外调用 AddTransient。宿主构建后、开始收消息前调用 ValidateNexDDD。检查仅查看列出的桥接类，不扫描全部程序集，不提前创建依赖租户的处理器。

- 同名同版本必须对应相同的消息类型。同组重复绑定会被拒绝。事件可以并存多个版本，消费组独立。
- 选择该核验后，本宿主全部 NexDDD 消费入口须与所有显式桥接类上的公开实例方法逐一对应。使用明确的 Group 和完整主题，方法接收 IntegrationEnvelope。漏配、错组、错版本、重复路由都会使启动失败。常量中的版本同时由契约特性与主题匹配检查保护。
- 保留直接注册 CAP 类及显式 AddConsumer 的方式。仅发布的宿主和直接订阅原生负载的类无须参与此检查。使用通配符、动态主题或多种消息组件的宿主应显式配置并单独验证。静态检查无法证明方法体转发使用正确组，需保留真实双组投递测试。
- 无需生成动态类型或替代 CAP 的订阅发现。Core 只公开 ConsumerRoute 描述。CAP 包不依赖 EF，事务绑定仍由 PostgreSQL 专用适配承担。失败通知的单个接收端抛错时继续通知后续接收端。
