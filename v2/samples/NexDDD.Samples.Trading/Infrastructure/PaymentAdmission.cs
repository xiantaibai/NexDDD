using System.Diagnostics;
using NexDDD.Diagnostics;

namespace NexDDD.Samples.Trading.Infrastructure;

/// <summary>在入账入口控制单实例的在途数量。由宿主单例持有，等待期间不会创建业务事务或占用数据库连接。</summary>
public sealed class PaymentAdmission : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly int _capacity;
    private int _users;

    /// <summary>按实例的连接预算设置处理和等待上限，超限请求直接退回调用方。</summary>
    /// <param name="concurrent">同时执行的入账数，默认十二，必须为正数。</param>
    /// <param name="waiting">允许额外等待的请求数，默认六十四，不能为负且总量不能超过整数上限。</param>
    public PaymentAdmission(int concurrent = 12, int waiting = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrent);
        ArgumentOutOfRangeException.ThrowIfNegative(waiting);
        _capacity = checked(concurrent + waiting);
        _slots = new SemaphoreSlim(concurrent, concurrent);
    }

    /// <summary>根据已授权的租户与账户确定写入节点，所有实例使用相同的排序。此提示不提供跨节点互斥。</summary>
    /// <param name="tenant">可信上下文中的租户号。</param>
    /// <param name="account">待变更账户号。</param>
    /// <param name="nodes">当前健康节点数，至少为一。</param>
    /// <returns>从零开始的节点下标。节点变更时仍须执行乐观并发校验。</returns>
    public static int Partition(long tenant, long account, int nodes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nodes);
        // 不采用进程随机化的哈希值，保证独立网关在节点列表相同时得到相同结果。
        var key = unchecked((ulong)tenant * 11400714819323198485UL + (ulong)account);
        return (int)(key % (uint)nodes);
    }

    /// <summary>先限制总在途量，再异步等待可用名额。取消的请求不会占用后续容量。</summary>
    /// <param name="ct">由 HTTP 请求或作业期限提供的取消信号。</param>
    /// <returns>成功时调用者必须释放许可。已满返回空，等待被取消时抛出取消异常。</returns>
    public ValueTask<IDisposable?> EnterAsync(CancellationToken ct) => AcquireAsync(Timeout.Infinite, ct);

    /// <summary>为交易入口单独设置排队时限。取得许可后不再计时，也不会缩短业务事务的取消期限。</summary>
    /// <param name="maxWaitMs">等待名额的正整数毫秒数，必须在一至 2147483647 之间。</param>
    /// <param name="ct">请求取消时中止等待并抛出取消异常。</param>
    /// <returns>成功时由调用者在入账结束后释放许可。队满或等待超时返回空，均未申请幂等键。</returns>
    public ValueTask<IDisposable?> EnterAsync(int maxWaitMs, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWaitMs);
        return AcquireAsync(maxWaitMs, ct);
    }

    /// <summary>先登记在途名额，再等待执行许可。只把成功交给调用者的名额留给租约释放。</summary>
    /// <param name="maxWaitMs">排队毫秒数，无限等待时仅响应调用者取消。</param>
    /// <param name="ct">请求的取消信号，取消优先于超时判断。</param>
    /// <returns>可重复释放的许可，超限时为空，取消异常直接传给调用者。</returns>
    private async ValueTask<IDisposable?> AcquireAsync(int maxWaitMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var measure = NexDiagnostics.Begin("trading.admission");
        var started = maxWaitMs == Timeout.Infinite ? 0 : Stopwatch.GetTimestamp();
        if (Interlocked.Increment(ref _users) > _capacity)
        {
            Interlocked.Decrement(ref _users);
            return null;
        }
        var acquired = false;
        Slot? slot = null;
        try
        {
            acquired = await _slots.WaitAsync(maxWaitMs, ct);
            ct.ThrowIfCancellationRequested();
            // 定时器和许可可能同时唤醒，恢复执行时已超时的请求不能开始付款。
            if (!acquired || started != 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= maxWaitMs)
                return null;
            slot = new Slot(this);
            measure.Succeed();
            return slot;
        }
        finally
        {
            if (slot == null)
            {
                if (acquired) _slots.Release();
                Interlocked.Decrement(ref _users);
            }
        }
    }

    /// <summary>仅在宿主等待所有在途请求退出后释放共享的信号量。</summary>
    public void Dispose() => _slots.Dispose();

    /// <summary>只向建立当前许可的入口归还一次处理名额，允许调用者重复释放。</summary>
    /// <param name="owner">发放名额的单例。</param>
    private sealed class Slot(PaymentAdmission owner) : IDisposable
    {
        private PaymentAdmission? _owner = owner;

        /// <summary>确保只有取得所有权的调用者才能释放名额。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } admission) return;
            admission._slots.Release();
            Interlocked.Decrement(ref admission._users);
        }
    }
}
