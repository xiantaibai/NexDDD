using NexDDD.Idempotency;

namespace NexDDD.Context;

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
