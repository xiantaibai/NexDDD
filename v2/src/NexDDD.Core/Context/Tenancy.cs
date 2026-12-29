namespace NexDDD.Context;

/// <summary>将未解析、已经授权的平台和具体租户分开处理。</summary>
public enum TenantKind
{
    /// <summary>尚未确定可信范围，禁止访问租户数据。</summary>
    Unresolved,
    /// <summary>经授权的平台操作范围，不自动拥有任意租户写权限。</summary>
    Host,
    /// <summary>具体租户范围，数据访问应限定到对应租户。</summary>
    Tenant
}

/// <summary>表示待校验或已授权的目标范围，本身不授予访问权限。</summary>
public readonly record struct TenantScope
{
    /// <summary>范围状态，区分未解析、平台与具体租户。</summary>
    public TenantKind Kind { get; }
    /// <summary>具体租户的标识，平台及未解析范围为空。</summary>
    public long? Id { get; }
    /// <summary>保存已经确定的范围类型和租户标识，由受控工厂创建具体范围。</summary>
    /// <param name="kind">待保存的租户、平台或未解析范围状态。</param>
    /// <param name="id">具体租户标识，平台和未解析状态为空。</param>
    private TenantScope(TenantKind kind, long? id) => (Kind, Id) = (kind, id);
    /// <summary>平台范围的候选值，进入前仍需平台授权。</summary>
    public static TenantScope Host => new(TenantKind.Host, null);
    /// <summary>构造具体租户的候选范围，调用方仍须通过租户授权检查后才能进入。</summary>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    /// <returns>携带指定租户标识的候选范围，尚未完成授权。</returns>
    public static TenantScope For(long id) => new(TenantKind.Tenant, id);
}

/// <summary>读取已通过授权的租户范围，未解析时禁止推断归属。</summary>
public interface ICurrentTenant
{
    /// <summary>已验证的当前范围，默认值表示尚未解析。</summary>
    TenantScope Tenant { get; }
    /// <summary>取得当前具体租户标识；平台或未解析范围没有租户标识时拒绝继续。</summary>
    /// <returns>当前已授权的具体租户标识。</returns>
    long RequireId() => Tenant.Id ?? throw new UnauthorizedAccessException("要求已授权的具体租户。");
}

/// <summary>从当前入口读取候选目标，返回空值表示该策略不适用。</summary>
public interface ITenantResolver
{
    /// <summary>尝试从当前入口解析候选租户；返回空值表示本策略不适用，结果仍需授权。</summary>
    /// <returns>本策略解析到的候选范围，不适用时为空。</returns>
    TenantScope? Resolve();
}

/// <summary>由宿主对照成员关系、服务授权和平台权限校验目标范围。</summary>
public interface ITenantAccess
{
    /// <summary>检查操作主体是否可以进入目标租户或平台范围，不根据主体类别隐式放行。</summary>
    /// <param name="actor">可信入口建立的操作主体。</param>
    /// <param name="target">需要进入且必须通过授权的目标范围。</param>
    /// <returns>主体获得目标租户或平台范围授权时为真。</returns>
    bool CanEnter(Actor actor, TenantScope target);
}

/// <summary>为当前已验证范围解析服务端逻辑数据源，连接内容仅传给基础设施。</summary>
public interface IConnectionStringResolver
{
    /// <summary>将当前已授权范围和逻辑数据源映射为连接配置，缺失配置时应明确失败。</summary>
    /// <param name="source">宿主约定的逻辑数据源名称，不是直接传入的连接字符串。</param>
    /// <returns>目标逻辑数据源的连接配置，仅供基础设施使用，不应写入日志。</returns>
    string Resolve(string source);
}

/// <summary>校验切换，必要时重新建立依赖作用域，在事务期间锁定授权范围。</summary>
public interface ITenantScope
{
    /// <summary>汇总入口候选并进入唯一且已授权的目标范围；释放句柄后恢复原范围。</summary>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    IDisposable Resolve();
    /// <summary>在授权检查后临时切换目标范围；活动工作单元期间禁止切换。</summary>
    /// <param name="target">需要进入且必须通过授权的目标范围。</param>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    IDisposable Change(TenantScope target);
    /// <summary>在目标范围内新建依赖注入作用域执行业务，结束或失败后释放服务并恢复上下文。</summary>
    /// <param name="target">需要进入且必须通过授权的目标范围。</param>
    /// <param name="operation">用于识别和选择审计范围的操作类型。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task RunAsync(TenantScope target, Func<IServiceProvider, CancellationToken, Task> operation, CancellationToken ct = default);
    /// <summary>锁定当前身份和租户以服务活动工作单元，释放句柄后解除本次锁定。</summary>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    IDisposable Pin();
}
