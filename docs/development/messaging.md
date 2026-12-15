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
