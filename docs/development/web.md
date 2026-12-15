# Web 入口、应用授权与缓存

从 v2 启动本机商品 API。示例使用进程内商品字典，重启即清空。创建接口返回 Guid，读取接口返回名称。

```bash
dotnet run --project samples/NexDDD.Samples.Basic.Api -c Release -- --urls http://127.0.0.1:5186
curl -H 'Content-Type: application/json' -d '{"name":"水表","items":[{"amount":2}]}' http://127.0.0.1:5186/products
curl "http://127.0.0.1:5186/products/替换为创建返回的标识"
```

调用 AddNexDDD().AddWeb() 后，按宿主需要先接入 ASP.NET Core 认证，再调用 UseNexDDD。默认读取已认证身份的 NameIdentifier 或 sub。服务调用应提供受信任的 IActorMapper。租户业务入口可用 UseNexDDD(resolveTenant: true)，须先登记多租户及候选解析器。登录等匿名入口可放在不同分支。

端点可用 RequirePermission。应用在命令、查询上声明 RequirePermission 特性时需要提供 IPermissionChecker，多项声明必须全部满足。也可为请求登记 IPermissionPolicy<T>。通过分发器调用时在行为和已完成回执读取之前检查。调用者不可绕过分发器直接执行处理器。未知异常只返回通用错误码和跟踪标识。已知领域错误的默认说明应适合公开展示，不附加私有参数。显式注册 IResponseStrategy 为 LegacyResponse 可使用旧式包裹格式。

在服务集合登记 ScopedCache、ICacheAccess 和 AddMemoryCache 或 AddDistributedMemoryCache 等官方实现。每次调用 ReadAsync 前由业务核实请求参数及资源权限，键的参数部分须覆盖完整查询条件。ICacheAccess 每次读取再次检查访问权并提供当前可见范围和权限版本。禁止使用客户端自行提供的范围。T14 使用两个官方内存实现和真实 SQL，分别覆盖列表、导出、汇总和撤权。

## 操作和关键审计

- 命令默认记录操作名称、主体、租户、跟踪标识、时间、耗时和结果，查询通过 IAuditSelection 选择。独立 IOperationAuditStore 应使用独立持久化资源。普通存储异常触发 ILogger 或 Trace 告警，保留原有业务结果。内部操作可能仍待提交，已发起而无法确认的提交记录为 Unknown。
- EF 保存时维护 ICreationAudited 和 IModificationAudited。审计主体以类型和原始标识组合，匿名主体单列。ICreationAudited 的创建字段禁止普通修改。框架使用宿主 TimeProvider 的 UTC 时间点，营业日由应用按时区计算。
- 在模型配置中调用 AuditChanges<T> 声明关键凭证，使用单一预分配主键。审计表 NexAudit 与业务写入共享同一上下文及事务。每种模型最多选择 32 个显式映射的非敏感字段，默认无字段，超过 256 字符的文本省略，未支持的类型隐藏。应在业务评审时排除客户隐私及自定义秘密。实体删除与修改记录跟踪器已知的原值。批量操作仅记录类型、动作和实际行数，不推断逐行旧值。直接 SQL 和外部写入另行审计。
- Trading 样例的 Ledger 通过 IHasOccurrenceTime 保留事实时间。关键凭证只选择金额、方向和余额。T07 的故障在 EF 即将执行真实凭证插入时注入。T12 核对原始 UTC 时刻与上海日期，嵌套字段错误由 ValidationTests 在非 HTTP 入口验证。

在 v2 目录运行交易 API。

```bash
bash eng/with-database.sh postgres dotnet run --project samples/NexDDD.Samples.Trading.Api -c Release --no-build -- --urls http://127.0.0.1:5187
```

GET /actor 显示主体类型。POST /payments 只接受带有相应账户和借贷授权的官方 Bearer 票据。示例使用临时密钥，不对外签发票据。TradingHttpTests 在本机 Kestrel 用同一宿主的受保护票据检查四种主体，只有获准的服务能入账。
