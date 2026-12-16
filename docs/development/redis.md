# Redis 可选能力

在 v2 运行以下验证，脚本在本机动态端口创建 Redis 及 PostgreSQL，结束自动停止容器。

```bash
dotnet restore NexDDD.slnx -m:1
bash eng/with-redis.sh
bash eng/with-database.sh postgres dotnet run --project samples/NexDDD.Samples.Trading -c Release --no-build
```

应用提供共享 IConnectionMultiplexer，按需登记 AddRedisIdempotency 和 AddRedisLock。命令定义独立的 IIdempotencyPolicy 与 ICommandLockPolicy，按验证、幂等、锁、工作单元的顺序登记。未提供锁策略时不自动加锁。后台任务可单独使用 IDistributedLock.TryAcquireAsync，须观察 Lost 并异步释放。

- 处理超时保存在记录中，未确认的占位不会按处理超时自动消失。允许接管与否由策略决定，默认要求核实。完成时再设置 Redis 生存期。脚本按执行者、指纹和状态条件执行，旧执行者不能覆盖新占位。多节点需校准时钟。
- Redis 与交易库没有共同提交点。业务提交后写 Redis 失败时返回待核实，不能根据 Redis 无记录推断业务未执行。交易必须保留持久唯一约束与回执依据。需要同事务语义时使用数据库实现。
- 单实例锁使用随机执行者，按租期约三分之一续约。无法确认续约时取消执行，尚未提交的工作单元进入仅回滚状态。进程停顿、网络隔离或 Redis 故障切换可能推迟失锁通知。关键资源仍需数据库并发条件或唯一约束。
- RedisTests 验证 7.4.12 的条件接管、完成保留与到期、续约跨过初始租期、替换所有者后的条件释放、丢锁后提前保存回滚，以及提交后清除占位造成的完成失败。最后一项通过新上下文核对余额 300、凭证一条、流水一条。Trading 控制台和常规数据库测试不登记 Redis。

## M6 的恢复边界

- 已完成记录的逻辑到期与数据库规则一致，允许用新指纹重新领取，同时取消旧的物理 TTL。仍在处理的记录不会因到期自动删除。详见[幂等契约](database-matrix.md)和[人工核实](messaging.md)。
- 业务没有工作单元且执行抛错，或者业务事务已经提交但外层行为失败时，不释放 Redis 占位。重复请求在超时前收到 Processing，超时后默认 Uncertain。真实 Redis 测试分别核对两条故障路径的执行次数。
- 资金或外部副作用场景保持 AllowTakeover 为 false。Redis 无法阻止已失去所有权的进程提交另一数据库的事务。若显式启用接管，必须有业务侧独立防重、核实和阻止旧写入的保障。消息消费始终禁止仅凭超时接管。
