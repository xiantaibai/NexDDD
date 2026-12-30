using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Diagnostics;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Locking;

/// <summary>在同一宿主内按命令和操作范围合并对热点资源的等待，不承担跨进程互斥责任。</summary>
/// <typeparam name="T">已显式配置排队的命令。</typeparam>
/// <param name="resourceKey">业务提供的无状态资源标识选择器。</param>
/// <param name="maxWaiting">每个资源除执行者外允许等待的请求数。</param>
/// <param name="maxWait">自进入本机队列起的等待时限，空值表示仅响应调用方取消。</param>
internal sealed class CommandQueue<T>(Func<T, string> resourceKey, int maxWaiting, TimeSpan? maxWait)
{
    private readonly Dictionary<(string Scope, string Resource), Entry> _entries = [];

    /// <summary>持有某个资源的一个执行许可和所有仍可能接触许可的请求数。</summary>
    private sealed class Entry
    {
        /// <summary>每次只放行一个外层命令，等待者支持独立取消。</summary>
        internal SemaphoreSlim Permit { get; } = new(1, 1);

        /// <summary>由目录锁保护，包含持有许可的请求和已登记的等待者。</summary>
        internal long Users { get; set; }
    }

    /// <summary>按资源异步排队，只有取得许可才调用后续管线；取消和失败均归还名额。</summary>
    /// <typeparam name="R">命令的业务结果。</typeparam>
    /// <param name="scope">已验证的操作范围，未启用多租户时使用单一范围。</param>
    /// <param name="command">已经通过授权和前置校验的命令。</param>
    /// <param name="next">取得执行许可后才开始的锁及工作单元管线。</param>
    /// <param name="ct">等待和业务操作共享的取消信号。</param>
    /// <returns>后续管线的结果，超过容量或排队时限时抛出资源忙异常，调用方取消则保留取消异常。</returns>
    internal async Task<R> RunAsync<R>(string scope, T command, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var resource = resourceKey(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var key = (scope, resource);
        var started = maxWait.HasValue ? Stopwatch.GetTimestamp() : NexDiagnostics.QueueStart;
        Entry entry;
        bool busy;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
                _entries.Add(key, entry = new Entry());
            busy = entry.Users > maxWaiting;
            if (!busy) entry.Users++;
        }
        // 监听器由宿主提供，不能在保护全部资源的临界区内调用。
        if (busy)
        {
            NexDiagnostics.QueueFinished(started, "busy");
            throw new LockUnavailableException();
        }

        var acquired = false;
        long held = 0;
        try
        {
            try
            {
                // 只给等待许可设置时限，不创建可能在业务已开始后取消写入的定时令牌。
                var waitMs = maxWait is { } limit
                    ? (int)Math.Ceiling(Math.Max(0, (limit - Stopwatch.GetElapsedTime(started)).TotalMilliseconds))
                    : Timeout.Infinite;
                acquired = await entry.Permit.WaitAsync(waitMs, ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                NexDiagnostics.QueueFinished(started, "cancelled");
                throw;
            }
            // 定时器和许可唤醒可能同时到达，已超时的请求即使抢到许可也不能进入后续事务。
            if (!acquired || maxWait is { } budget && Stopwatch.GetElapsedTime(started) >= budget)
            {
                NexDiagnostics.QueueFinished(started, "timeout");
                throw new LockUnavailableException();
            }
            held = NexDiagnostics.HoldStart;
            NexDiagnostics.QueueFinished(started, "acquired");
            ct.ThrowIfCancellationRequested();
            return await next(ct);
        }
        finally
        {
            // 先归还许可，再注销引用。排队期间取消的请求只注销引用，不能替当前执行者释放许可。
            var released = held == 0 ? 0 : Stopwatch.GetTimestamp();
            if (acquired) entry.Permit.Release();
            lock (_entries)
            {
                if (--entry.Users == 0)
                {
                    _entries.Remove(key);
                    entry.Permit.Dispose();
                }
            }
            NexDiagnostics.HoldFinished(held, released);
        }
    }
}

/// <summary>在幂等确认之后进入本机队列，避免等待期间占用数据库事务或分布式锁。</summary>
/// <typeparam name="T">需要按资源排队的命令。</typeparam>
/// <typeparam name="R">命令结果类型。</typeparam>
/// <param name="queue">当前宿主为该命令独立维护的资源队列。</param>
/// <param name="services">当前命令作用域，用于识别嵌套、已有事务和租户范围。</param>
internal sealed class CommandQueueBehavior<T, R>(CommandQueue<T> queue, IServiceProvider services)
    : ICommandBehavior<T, R> where T : ICommand<R>
{
    /// <summary>仅对尚未开始事务的外层命令排队，避免子命令等待父命令持有的许可。</summary>
    /// <param name="request">当前写入请求。</param>
    /// <param name="next">后续行为和处理器。</param>
    /// <param name="ct">等待和处理过程的取消信号。</param>
    /// <returns>命令结果，队列已满或执行失败时向上传播异常。</returns>
    public Task<R> InvokeAsync(T request, Func<CancellationToken, Task<R>> next, CancellationToken ct)
    {
        if (services.GetRequiredService<CommandExecution>().Nested ||
            services.GetService<IUnitOfWorkManager>()?.Current is not null)
            return next(ct);
        var scope = services.GetService<IOperationScope>()?.Key ?? "single";
        return queue.RunAsync(scope, request, next, ct);
    }
}
