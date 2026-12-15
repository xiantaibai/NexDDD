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
