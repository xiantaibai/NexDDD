# 租户与数据访问

在宿主调用 AddNexDDD 后按需登记 AddMultiTenancy。映射函数只接收已通过 ITenantAccess 的范围和逻辑数据源名。找不到独库连接即失败。连接解析可替换为服务端 IConnectionStringResolver。不要将连接内容放入上下文、消息和日志。

由可信入口根据已验证的声明或服务身份调用 IActorScope.Enter。用户保留原始字符串，ICurrentUser.GetId<T> 使用固定区域规则转换。没有用户和无法转换分别报错。匿名、系统和服务的 UserId 均为空，审计用 Actor.Kind 和 Actor.Id 区分。用 ICurrentContext 同时读取租户、主体及跟踪标识。

ITenantScope.Resolve 汇总候选，冲突、缺失、未授权均拒绝。Change 只变更范围，不能复用已经选择连接的上下文。切库请使用 RunAsync 并从回调参数取新的依赖。工作单元期间不允许改变主体和租户。未启用模块时无需提供租户。

RoutingTests 在共享库和独库依次执行 1、3、2、3、1，核对写入分布，并模拟异常与取消。ContextTests 验证并行恢复、冲突候选及已结束身份的撤销。运行方式见 [数据库矩阵](database-matrix.md)。

## EF 的访问边界

带 IHasTenant 的模型应继承 TenantDbContext，在业务映射完成后调用 model.ConfigureNexDDD(this)。TenantId、IsDeleted 和 Version 分别参与关系数据库并发检查。IHasTenant 仅用于租户专属表。公共数据单独建模，宿主决定授权方式。

- 普通仓储、ILinqQuery 和集合操作应用对应的 IDataRule<T>。多个规则取交集。需要业务数据权限的模型应显式注册规则。每条规则可单独根据宿主授权缩放自身范围。写条件只用映射的主键或并发字段，业务应对部门等字段配置 IsConcurrencyToken，防止伪造原值通过校验。
- IRestrictedReader 的回收站查询保留租户和业务范围，平台查询只忽略租户过滤并限定显式集合。IExtendedReadAccess 应逐个核实目标与当前物理库的关系及允许的范围。两种入口只提供无跟踪投影。
- 直接使用 EF 的普通查询保留全局租户和软删除条件，业务数据规则须显式应用。跟踪缓存、手工忽略全局过滤器、手写 SQL、直接执行集合语句和自行创建的上下文均属于受信基础设施边界。禁止向外部开放任意查询表达式或 SQL。
- 对外部输入先经仓储加载目标再修改。直接附加对象的保存仍以租户和并发条件限制数据库写入，但无法凭空恢复原始字段。批量更新时只允许普通业务属性。显式 ID 取去重数并要求全匹配，条件更新限定可写范围。

T08 已分别在 PostgreSQL、SQL Server 和 MySQL 上用真实数据库复验。伪造同租户的对象不能修改或删除另一租户的原记录。100 个目标有 2 个越界时全部回滚，按条件处理同一集合时仅 98 行变更至版本 2。IsolationTests 断言实际更新的 WHERE 包含 TenantId、Department、IsDeleted 与 Version，物理删除另验 TenantId。平台投影取两个共库租户，拒绝夹带第三个独库租户。

M6 启动时拒绝重复 AddMultiTenancy，避免新的授权规则与旧的连接解析同时生效。EF 写入权限表达式仅在单次保存内按映射类型和规则复用编译结果，仍逐行校验授权前后的值。权限规则应从当次有效身份和权限快照构造。下一次保存重新读取规则，不跨请求缓存已编译的租户闭包。
