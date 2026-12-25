using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;

namespace NexDDD.Context;

/// <summary>区分真实操作来源，避免把缺失用户当作内部系统。</summary>
public enum ActorKind
{
    /// <summary>匿名入口，没有可用主体标识。</summary>
    Anonymous,
    /// <summary>经可信入口确认的用户身份。</summary>
    User,
    /// <summary>执行内部任务的系统主体，仍需独立授权。</summary>
    System,
    /// <summary>经可信入口确认的服务身份，仍受租户及业务权限限制。</summary>
    Service
}

/// <summary>由可信入口根据认证结果建立主体，保留原始标识及其来源类型。</summary>
public sealed record Actor
{
    /// <summary>不携带主体标识的匿名身份，供尚未建立可信入口时使用。</summary>
    public static Actor Anonymous { get; } = new(ActorKind.Anonymous);
    /// <summary>主体的实际来源类型，类型本身不授予业务权限。</summary>
    public ActorKind Kind { get; }
    /// <summary>身份体系中的原始主体标识，匿名主体为空。</summary>
    public string? Id { get; }

    /// <summary>校验并创建操作主体；匿名主体不能携带标识，其他主体必须提供非空标识。</summary>
    /// <param name="kind">真实主体来源，匿名以外的类别均要求非空标识。</param>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    public Actor(ActorKind kind, string? id = null)
    {
        if (!Enum.IsDefined(kind) || (kind == ActorKind.Anonymous ? id is not null : string.IsNullOrWhiteSpace(id)))
            throw new ArgumentException("主体类型与标识不匹配。");
        Kind = kind;
        Id = id;
    }
}

/// <summary>仅在操作主体属于用户时提供用户标识，格式错误与缺失用户分别报错。</summary>
public interface ICurrentUser
{
    /// <summary>当前可信入口建立的主体，可为用户、系统、服务或匿名。</summary>
    Actor Actor { get; }
    /// <summary>仅当主体类型为用户时返回原始用户标识，其他主体为空。</summary>
    string? UserId => Actor.Kind == ActorKind.User ? Actor.Id : null;
    /// <summary>按固定区域格式解析当前用户标识；没有用户或格式不匹配时由异常明确报告，避免误用默认标识。</summary>
    /// <typeparam name="T">用户标识的目标类型，须支持固定区域格式解析。</typeparam>
    /// <returns>由原始用户标识解析得到的目标类型值。</returns>
    T GetId<T>() where T : IParsable<T> =>
        T.Parse(UserId ?? throw new InvalidOperationException("当前没有用户。"), CultureInfo.InvariantCulture);
}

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

/// <summary>提供跨入口的跟踪标识，不携带凭据及请求内容。</summary>
public interface ICurrentTrace
{
    /// <summary>用于跨入口关联操作的追踪标识，未建立时为空，不包含凭据。</summary>
    string? TraceId { get; }
}

/// <summary>将操作身份、目标租户和追踪信息组合成统一只读视图。</summary>
public interface ICurrentContext : ICurrentUser, ICurrentTenant, ICurrentTrace;

/// <summary>仅供已认证的宿主入口建立身份，切换身份时重新解析租户。</summary>
public interface IActorScope
{
    /// <summary>建立可信入口身份并重置租户范围；释放返回的句柄时恢复原上下文。</summary>
    /// <param name="actor">可信入口建立的操作主体。</param>
    /// <param name="traceId">可选的操作追踪标识，用于串联日志与链路。</param>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    IDisposable Enter(Actor actor, string? traceId = null);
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

/// <summary>在宿主独立的异步调用链上维护可撤销的授权范围，阻止逃逸任务继续使用旧身份。</summary>
internal sealed class OperationContext : ICurrentContext, IActorScope, IOperationScope
{
    private readonly AsyncLocal<Frame?> _current = new();
    /// <summary>当前仍有效的异步上下文帧，已撤销的帧视为空，避免逃逸任务沿用旧身份。</summary>
    private Frame? Current => _current.Value is { Active: true } frame ? frame : null;
    /// <summary>有效帧中的主体，无有效帧时返回匿名身份。</summary>
    public Actor Actor => Current?.Actor ?? Actor.Anonymous;
    /// <summary>有效帧中的租户范围，无有效帧时保持未解析。</summary>
    public TenantScope Tenant => Current?.Tenant ?? default;
    /// <summary>当前帧的追踪标识，未建立时为空。</summary>
    public string? TraceId => Current?.Trace;
    /// <summary>由已验证范围构造的操作分区；未解析时抛出未授权异常，避免生成无归属的键。</summary>
    public string Key => Tenant.Kind switch
    {
        TenantKind.Host => "host",
        TenantKind.Tenant => FormattableString.Invariant($"tenant/{Tenant.Id}"),
        _ => throw new UnauthorizedAccessException("尚未解析目标范围。")
    };

    /// <summary>压入入口身份并清空租户，防止新身份沿用上一入口的租户授权。</summary>
    /// <param name="actor">可信入口建立的操作主体。</param>
    /// <param name="traceId">可选的操作追踪标识，用于串联日志与链路。</param>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    public IDisposable Enter(Actor actor, string? traceId = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return Push(actor, default, traceId);
    }

    /// <summary>压入共享有效标记的异步上下文帧；有活动工作单元时拒绝切换，释放必须遵守嵌套顺序。</summary>
    /// <param name="actor">可信入口建立的操作主体。</param>
    /// <param name="tenant">当前帧绑定的已验证租户或平台范围。</param>
    /// <param name="trace">当前操作的追踪标识。</param>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    internal IDisposable Push(Actor actor, TenantScope tenant, string? trace)
    {
        var previous = Current;
        if (previous?.Pins > 0)
            throw new InvalidOperationException("工作单元期间不能切换身份或租户。");
        var frame = new Frame(actor, tenant, trace);
        _current.Value = frame;
        return new Lease(() =>
        {
            if (Current != frame || frame.Pins != 0)
                throw new InvalidOperationException("须先结束内部范围与工作单元。");
            frame.Active = false;
            _current.Value = previous;
        });
    }

    /// <summary>校验范围已经解析并增加锁定计数，返回一次性句柄供工作单元结束时解除锁定。</summary>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    internal IDisposable Pin()
    {
        _ = Key;
        var frame = Current!;
        Interlocked.Increment(ref frame.Pins);
        return new Lease(() => Interlocked.Decrement(ref frame.Pins));
    }

    /// <summary>保留作用域有效性及活动工作单元数量，异步分支共享撤销状态。</summary>
    /// <param name="actor">可信入口建立的操作主体。</param>
    /// <param name="tenant">当前帧绑定的已验证租户或平台范围。</param>
    /// <param name="trace">当前操作的追踪标识。</param>
    private sealed class Frame(Actor actor, TenantScope tenant, string? trace)
    {
        internal readonly Actor Actor = actor;
        internal readonly TenantScope Tenant = tenant;
        internal readonly string? Trace = trace;
        internal volatile bool Active = true;
        internal int Pins;
    }

    /// <summary>一次性恢复上下文，顺序错误时保留后续正确释放的机会。</summary>
    /// <param name="release">恢复上下文或解除锁定的一次性操作。</param>
    private sealed class Lease(Action release) : IDisposable
    {
        private bool _released;
        /// <summary>按嵌套顺序恢复上下文或解除锁定；成功释放后重复调用无效，失败时保留再次释放的机会。</summary>
        public void Dispose()
        {
            if (_released) return;
            release();
            _released = true;
        }
    }
}

/// <summary>汇总候选并拒绝冲突，统一检查手工切换和后台任务的目标授权。</summary>
/// <param name="context">当前宿主维护的身份及租户上下文。</param>
/// <param name="access">用于核实目标范围访问资格的授权策略。</param>
/// <param name="resolvers">从入口读取候选目标的解析策略集合。</param>
/// <param name="factory">创建独立依赖注入作用域的工厂。</param>
internal sealed class TenantManager(OperationContext context, ITenantAccess access, IEnumerable<ITenantResolver> resolvers,
    IServiceScopeFactory factory) : ITenantScope
{
    /// <summary>合并所有解析策略的候选并去重，仅在恰有一个目标时继续授权切换。</summary>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    public IDisposable Resolve()
    {
        var candidates = resolvers.Select(r => r.Resolve()).OfType<TenantScope>().Distinct().ToArray();
        return candidates.Length == 1 ? Change(candidates[0]) : throw new UnauthorizedAccessException("缺少或存在冲突的租户目标。");
    }

    /// <summary>先核实主体对目标范围的授权，再压入上下文，未解析目标始终拒绝。</summary>
    /// <param name="target">需要进入且必须通过授权的目标范围。</param>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    public IDisposable Change(TenantScope target)
    {
        if (target.Kind == TenantKind.Unresolved || !access.CanEnter(context.Actor, target))
            throw new UnauthorizedAccessException("目标范围未获授权。");
        return context.Push(context.Actor, target, context.TraceId);
    }

    /// <summary>切换到已授权范围并创建独立服务作用域，等待业务结束后按顺序释放和恢复。</summary>
    /// <param name="target">需要进入且必须通过授权的目标范围。</param>
    /// <param name="operation">用于识别和选择审计范围的操作类型。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public async Task RunAsync(TenantScope target, Func<IServiceProvider, CancellationToken, Task> operation, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var change = Change(target);
        await using var scope = factory.CreateAsyncScope();
        await operation(scope.ServiceProvider, ct);
    }

    /// <summary>将工作单元的范围锁定委托给共享上下文，返回解锁句柄。</summary>
    /// <returns>用于结束本次范围或锁定的一次性释放句柄。</returns>
    public IDisposable Pin() => context.Pin();
}

/// <summary>登记只读上下文，并按需启用租户策略、连接选择和幂等分区。</summary>
public static class ContextExtensions
{
    /// <summary>注册宿主独立的异步上下文，并将身份、租户和追踪只读接口映射到同一实例。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    internal static void AddContext(IServiceCollection services)
    {
        services.TryAddSingleton<OperationContext>();
        services.TryAddSingleton<ICurrentContext>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentUser>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTrace>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTenant>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<IActorScope>(sp => sp.GetRequiredService<OperationContext>());
    }

    /// <summary>登记租户授权、范围管理和连接查找；只允许启用一次，以保持策略和连接配置一致。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="lookup">根据已验证租户范围和逻辑数据源查找连接的委托，缺失时返回空值。</param>
    /// <typeparam name="TAccess">宿主提供的租户访问授权策略类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddMultiTenancy<TAccess>(this INexDddBuilder builder,
        Func<TenantScope, string, string?> lookup) where TAccess : class, ITenantAccess
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (builder.Services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(ITenantScope)))
            throw new InvalidOperationException("请仅调用一次 AddMultiTenancy，避免租户权限和连接解析配置不一致。");
        builder.Services.AddScoped<ITenantAccess, TAccess>();
        builder.Services.AddScoped<ITenantScope, TenantManager>();
        builder.Services.AddSingleton<IOperationScope>(sp => sp.GetRequiredService<OperationContext>());
        builder.Services.TryAddScoped<IConnectionStringResolver>(sp =>
            new Connections(sp.GetRequiredService<ICurrentTenant>(), lookup));
        return builder;
    }

    /// <summary>在每次解析时检查目标，缺失独库配置时拒绝回退到共库。</summary>
    /// <param name="current">当前可信身份及租户范围的只读视图。</param>
    /// <param name="lookup">根据已验证租户范围和逻辑数据源查找连接的委托，缺失时返回空值。</param>
    private sealed class Connections(ICurrentTenant current, Func<TenantScope, string, string?> lookup) : IConnectionStringResolver
    {
        /// <summary>按当前已验证租户查找逻辑数据源，未解析范围或缺失连接时拒绝回退。</summary>
        /// <param name="source">需要在当前授权范围内查找的逻辑数据源名称。</param>
        /// <returns>当前已验证范围对应的连接配置，不会回退到其他租户。</returns>
        public string Resolve(string source)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            if (current.Tenant.Kind == TenantKind.Unresolved)
                throw new UnauthorizedAccessException("禁止为未解析范围获取连接。");
            var connection = lookup(current.Tenant, source);
            return !string.IsNullOrWhiteSpace(connection) ? connection : throw new InvalidOperationException("未配置目标数据源。");
        }
    }
}
