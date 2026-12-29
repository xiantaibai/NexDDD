using System.Globalization;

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
