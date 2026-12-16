using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;

namespace NexDDD.Context;

/// <summary>区分真实操作来源，避免把缺失用户当作内部系统。</summary>
public enum ActorKind { Anonymous, User, System, Service }

/// <summary>由可信入口根据认证结果建立主体，保留原始标识及其来源类型。</summary>
public sealed record Actor
{
    public static Actor Anonymous { get; } = new(ActorKind.Anonymous);
    public ActorKind Kind { get; }
    public string? Id { get; }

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
    Actor Actor { get; }
    string? UserId => Actor.Kind == ActorKind.User ? Actor.Id : null;
    T GetId<T>() where T : IParsable<T> =>
        T.Parse(UserId ?? throw new InvalidOperationException("当前没有用户。"), CultureInfo.InvariantCulture);
}

/// <summary>将未解析、已经授权的平台和具体租户分开处理。</summary>
public enum TenantKind { Unresolved, Host, Tenant }

/// <summary>表示待校验或已授权的目标范围，本身不授予访问权限。</summary>
public readonly record struct TenantScope
{
    public TenantKind Kind { get; }
    public long? Id { get; }
    private TenantScope(TenantKind kind, long? id) => (Kind, Id) = (kind, id);
    public static TenantScope Host => new(TenantKind.Host, null);
    public static TenantScope For(long id) => new(TenantKind.Tenant, id);
}

/// <summary>读取已通过授权的租户范围，未解析时禁止推断归属。</summary>
public interface ICurrentTenant
{
    TenantScope Tenant { get; }
    long RequireId() => Tenant.Id ?? throw new UnauthorizedAccessException("要求已授权的具体租户。");
}

/// <summary>提供跨入口的跟踪标识，不携带凭据及请求内容。</summary>
public interface ICurrentTrace
{
    string? TraceId { get; }
}

/// <summary>将操作身份、目标租户和追踪信息组合成统一只读视图。</summary>
public interface ICurrentContext : ICurrentUser, ICurrentTenant, ICurrentTrace;

/// <summary>仅供已认证的宿主入口建立身份，切换身份时重新解析租户。</summary>
public interface IActorScope
{
    IDisposable Enter(Actor actor, string? traceId = null);
}

/// <summary>从当前入口读取候选目标，返回空值表示该策略不适用。</summary>
public interface ITenantResolver
{
    TenantScope? Resolve();
}

/// <summary>由宿主对照成员关系、服务授权和平台权限校验目标范围。</summary>
public interface ITenantAccess
{
    bool CanEnter(Actor actor, TenantScope target);
}

/// <summary>为当前已验证范围解析服务端逻辑数据源，连接内容仅传给基础设施。</summary>
public interface IConnectionStringResolver
{
    string Resolve(string source);
}

/// <summary>校验切换，必要时重新建立依赖作用域，在事务期间锁定授权范围。</summary>
public interface ITenantScope
{
    IDisposable Resolve();
    IDisposable Change(TenantScope target);
    Task RunAsync(TenantScope target, Func<IServiceProvider, CancellationToken, Task> operation, CancellationToken ct = default);
    IDisposable Pin();
}

/// <summary>在宿主独立的异步调用链上维护可撤销的授权范围，阻止逃逸任务继续使用旧身份。</summary>
internal sealed class OperationContext : ICurrentContext, IActorScope, IOperationScope
{
    private readonly AsyncLocal<Frame?> _current = new();
    private Frame? Current => _current.Value is { Active: true } frame ? frame : null;
    public Actor Actor => Current?.Actor ?? Actor.Anonymous;
    public TenantScope Tenant => Current?.Tenant ?? default;
    public string? TraceId => Current?.Trace;
    public string Key => Tenant.Kind switch
    {
        TenantKind.Host => "host",
        TenantKind.Tenant => FormattableString.Invariant($"tenant/{Tenant.Id}"),
        _ => throw new UnauthorizedAccessException("尚未解析目标范围。")
    };

    public IDisposable Enter(Actor actor, string? traceId = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return Push(actor, default, traceId);
    }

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

    internal IDisposable Pin()
    {
        _ = Key;
        var frame = Current!;
        Interlocked.Increment(ref frame.Pins);
        return new Lease(() => Interlocked.Decrement(ref frame.Pins));
    }

    /// <summary>保留作用域有效性及活动工作单元数量，异步分支共享撤销状态。</summary>
    private sealed class Frame(Actor actor, TenantScope tenant, string? trace)
    {
        internal readonly Actor Actor = actor;
        internal readonly TenantScope Tenant = tenant;
        internal readonly string? Trace = trace;
        internal volatile bool Active = true;
        internal int Pins;
    }

    /// <summary>一次性恢复上下文，顺序错误时保留后续正确释放的机会。</summary>
    private sealed class Lease(Action release) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            release();
            _released = true;
        }
    }
}

/// <summary>汇总候选并拒绝冲突，统一检查手工切换和后台任务的目标授权。</summary>
internal sealed class TenantManager(OperationContext context, ITenantAccess access, IEnumerable<ITenantResolver> resolvers,
    IServiceScopeFactory factory) : ITenantScope
{
    public IDisposable Resolve()
    {
        var candidates = resolvers.Select(r => r.Resolve()).OfType<TenantScope>().Distinct().ToArray();
        return candidates.Length == 1 ? Change(candidates[0]) : throw new UnauthorizedAccessException("缺少或存在冲突的租户目标。");
    }

    public IDisposable Change(TenantScope target)
    {
        if (target.Kind == TenantKind.Unresolved || !access.CanEnter(context.Actor, target))
            throw new UnauthorizedAccessException("目标范围未获授权。");
        return context.Push(context.Actor, target, context.TraceId);
    }

    public async Task RunAsync(TenantScope target, Func<IServiceProvider, CancellationToken, Task> operation, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var change = Change(target);
        await using var scope = factory.CreateAsyncScope();
        await operation(scope.ServiceProvider, ct);
    }

    public IDisposable Pin() => context.Pin();
}

/// <summary>登记只读上下文，并按需启用租户策略、连接选择和幂等分区。</summary>
public static class ContextExtensions
{
    internal static void AddContext(IServiceCollection services)
    {
        services.TryAddSingleton<OperationContext>();
        services.TryAddSingleton<ICurrentContext>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentUser>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTrace>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<ICurrentTenant>(sp => sp.GetRequiredService<OperationContext>());
        services.TryAddSingleton<IActorScope>(sp => sp.GetRequiredService<OperationContext>());
    }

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
    private sealed class Connections(ICurrentTenant current, Func<TenantScope, string, string?> lookup) : IConnectionStringResolver
    {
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
