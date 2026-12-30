using Microsoft.Extensions.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>由业务显式选择可重算的外层命令，在冲突事务确认回滚后重新进入完整管线。</summary>
public interface IConcurrencyRetry
{
    /// <summary>仅重试已确认回滚的外层并发冲突。首次立即重算，后续随机等待最多三十二毫秒，再新建作用域执行完整管线。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="maxRetries">首次执行之外允许的最大重试次数，必须大于或等于零。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    /// <returns>首个成功尝试的业务结果，超过次数或缺少回滚证据时异常向外传播。</returns>
    Task<R> SendAsync<R>(ICommand<R> command, int maxRetries, CancellationToken ct = default);
}

/// <summary>为每一次重算重新解析写上下文，禁止接管已有工作单元或重试未决提交。</summary>
/// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
internal sealed class ConcurrencyRetry(IServiceProvider services) : IConcurrencyRetry
{
    /// <summary>拒绝已有命令或工作单元中的重试；仅当冲突带有当前管理器确认的回滚证据时重新创建作用域执行。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="maxRetries">首次执行之外允许的最大重试次数，必须大于或等于零。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    /// <returns>本次尝试或后续已确认回滚后重算得到的业务结果。</returns>
    public async Task<R> SendAsync<R>(ICommand<R> command, int maxRetries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (services.GetRequiredService<IUnitOfWorkManager>().Current is not null ||
            services.GetRequiredService<CommandExecution>().ExecutingCommand)
            throw new InvalidOperationException("重试仅适用于尚未开启工作单元的外层命令。");

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // 前次迭代的作用域、事务和锁已经释放。连续冲突时错开竞争者，避免同步重试。
            if (attempt >= 2)
            {
                var ceiling = 1 << Math.Min(attempt, 5);
                var delay = TimeSpan.FromMilliseconds(Random.Shared.Next(1, ceiling + 1));
                await Task.Delay(delay, services.GetRequiredService<TimeProvider>(), ct);
            }
            await using var scope = services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
            var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
            try
            {
                return await dispatcher.SendAsync(command, ct);
            }
            catch (ConcurrencyConflictException ex)
            {
                if (ex.RolledBackBy?.TryGetTarget(out var owner) != true || !ReferenceEquals(manager, owner))
                {
                    NexDiagnostics.Decision("command.retry", "unverified");
                    throw;
                }
                if (attempt >= maxRetries)
                {
                    NexDiagnostics.Decision("command.retry", "exhausted");
                    throw;
                }
                // 释放本次作用域后重新授权、占位、加锁、加载并计算。
                NexDiagnostics.Decision("command.retry", "scheduled");
            }
        }
    }
}
