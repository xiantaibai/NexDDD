# 租户与数据访问

在宿主调用 AddNexDDD 后按需登记 AddMultiTenancy。映射函数只接收已通过 ITenantAccess 的范围和逻辑数据源名。找不到独库连接即失败。连接解析可替换为服务端 IConnectionStringResolver。不要将连接内容放入上下文、消息和日志。

由可信入口根据已验证的声明或服务身份调用 IActorScope.Enter。用户保留原始字符串，ICurrentUser.GetId<T> 使用固定区域规则转换。没有用户和无法转换分别报错。匿名、系统和服务的 UserId 均为空，审计用 Actor.Kind 和 Actor.Id 区分。用 ICurrentContext 同时读取租户、主体及跟踪标识。

ITenantScope.Resolve 汇总候选，冲突、缺失、未授权均拒绝。Change 只变更范围，不能复用已经选择连接的上下文。切库请使用 RunAsync 并从回调参数取新的依赖。工作单元期间不允许改变主体和租户。未启用模块时无需提供租户。

RoutingTests 在共享库和独库依次执行 1、3、2、3、1，核对写入分布，并模拟异常与取消。ContextTests 验证并行恢复、冲突候选及已结束身份的撤销。运行方式见 [数据库矩阵](database-matrix.md)。
