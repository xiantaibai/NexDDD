using Microsoft.Extensions.DependencyInjection;
using NexDDD.Dispatching;

namespace NexDDD.UnitOfWork;

/// <summary>向参与者通知命令新建的事务，参与者只能观察结果或否决提交，不能取得提交权。</summary>
/// <param name="context">管理器为该事务提供的参与上下文。</param>
internal delegate void UnitOfWorkStarted(IUnitOfWorkContext context);

/// <summary>由最外层命令拥有工作单元，内层异常使整个工作单元只能回滚。</summary>
/// <param name="manager">维护当前作用域工作单元的管理器。</param>
/// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
/// <typeparam name="R">业务处理返回的结果类型。</typeparam>
public sealed class UnitOfWorkBehavior<T, R>(IUnitOfWorkManager manager) : ICommandBehavior<T, R>
    where T : ICommand<R>
{
    private readonly IServiceProvider? _services;

    /// <summary>在直接构造入口上补充服务容器，使幂等占位能关联最终事务结果。</summary>
    /// <param name="manager">维护当前作用域工作单元的管理器。</param>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    public UnitOfWorkBehavior(IUnitOfWorkManager manager, IServiceProvider services) : this(manager) =>
        _services = services;

    /// <summary>嵌套调用沿用当前工作单元并在失败时否决提交；外层创建、完成并释放工作单元，记录并发冲突的回滚证据。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>内层步骤的业务结果，或外层确认提交后的业务结果。</returns>
    public async Task<R> InvokeAsync(T command, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        if (manager.Current is { } current)
        {
            try
            {
                var result = await next(ct);
                // 只有支持命令级保存的参与视图写入当前事务，提交仍由创建者负责。
                if (current is INestedCommandSave participant)
                    await participant.SaveCommandAsync(ct);
                return result;
            }
            catch (Exception ex)
            {
                // 即使外层业务捕获了内层异常，共享事务也必须保持不可提交状态。
                current.MarkRollbackOnly(ex);
                throw;
            }
        }
        await using var unit = await manager.BeginAsync(ct);
        if (_services != null)
            foreach (var started in _services.GetServices<UnitOfWorkStarted>())
                started(manager.Current ?? unit);
        try
        {
            var result = await next(ct);
            await unit.CompleteAsync(ct);
            return result;
        }
        catch (ConcurrencyConflictException conflict)
        {
            // 重试入口只接受工作单元结束后确认的回滚证据，不能把提交未知当作可安全重算。
            unit.OnFinished(outcome =>
            {
                conflict.RolledBackBy = outcome == TransactionOutcome.RolledBack ? new(manager) : null;
                return ValueTask.CompletedTask;
            });
            throw;
        }
    }
}
