using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.Context;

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
