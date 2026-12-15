using Microsoft.Extensions.DependencyInjection;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>由业务显式选择可重算的外层命令，在冲突事务确认回滚后重新进入完整管线。</summary>
public interface IConcurrencyRetry
{
    /// <summary>每次尝试都新建作用域。重试次数不含首次调用，零表示只执行一次。</summary>
    Task<R> SendAsync<R>(ICommand<R> command, int maxRetries, CancellationToken ct = default);
}

/// <summary>为每一次重算重新解析写上下文，禁止接管已有工作单元或重试未决提交。</summary>
internal sealed class ConcurrencyRetry(IServiceProvider services) : IConcurrencyRetry
{
    public async Task<R> SendAsync<R>(ICommand<R> command, int maxRetries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (services.GetRequiredService<IUnitOfWorkManager>().Current is not null ||
            services.GetRequiredService<IDispatcher>() is Dispatcher { ExecutingCommand: true })
            throw new InvalidOperationException("重试仅适用于尚未开启工作单元的外层命令。");

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
            var manager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
            try
            {
                return await dispatcher.SendAsync(command, ct);
            }
            catch (ConcurrencyConflictException ex) when (attempt < maxRetries &&
                ex.RolledBackBy?.TryGetTarget(out var owner) == true && ReferenceEquals(manager, owner))
            {
                // 释放本次作用域后重新授权、占位、加锁、加载并计算。
            }
        }
    }
}
