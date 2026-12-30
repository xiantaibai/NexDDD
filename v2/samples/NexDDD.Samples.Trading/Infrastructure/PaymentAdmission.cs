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
    public async ValueTask<IDisposable?> EnterAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Increment(ref _users) > _capacity)
        {
            Interlocked.Decrement(ref _users);
            return null;
        }
        try
        {
            await _slots.WaitAsync(ct);
            return new Slot(this);
        }
        catch
        {
            Interlocked.Decrement(ref _users);
            throw;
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
