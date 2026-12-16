# M7 接入与演练指南

## 消费事务与默认幂等存储

每个宿主建好容器后、开启监听前调用 `host.Services.ValidateNexDDD()`。订阅设置 `deduplicate: true` 时使用默认存储。事务消费选择 `AddDatabaseIdempotency()`，并保证与业务共用当前写上下文。非事务消费选择 `AddRedisIdempotency()`，外部副作用仍需业务去重和核实。命名实现只供明确选择该名称的策略使用。关闭去重时不检查存储能力。对同一宿主混合两种需要去重的消费事务模式，请拆分宿主。

通过类型注册、能力固定的扩展可在实现类上使用 `[StoreTransaction(true)]` 或 `[StoreTransaction(false)]`，声明必须和实例的 `Transactional` 一致。未声明的实现、工厂或动态能力仍兼容原入口，启动阶段只核对存在性，消费时在占位前再次核实实际能力。动态错配仍返回可重试失败，需要监控和纠正配置。配置校验不会构造租户上下文、业务处理器或建立 Redis 连接。
