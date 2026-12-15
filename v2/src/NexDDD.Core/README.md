# NexDDD.Core 2.0 预览

面向 .NET 10。领域模型只使用 BCL，其余模块引用官方依赖注入与日志抽象。注册入口为 services.AddNexDDD()。按需启用验证、授权、租户、幂等、资源锁、工作单元、消息与诊断。Guid 使用默认生成器，long 由应用传入或显式配置生成器。

持久化使用独立的 NexDDD.Provider.EntityFrameworkCore。NexDDD.Provider.Cap 负责消息投递，PostgreSQL 业务事务登记须配套 NexDDD.Provider.Cap.PostgreSql。Redis、Web 和 OpenTelemetry 均按需安装。请根据仓库的数据库矩阵和验收记录核对可用组合。本地预览不代表已完成生产验收。
