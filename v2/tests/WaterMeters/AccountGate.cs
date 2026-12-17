using System.Collections.Concurrent;

/// <summary>同一账户的有限等待位已满，调用端应明确记录拒绝。</summary>
sealed class QueueFullException : Exception;

/// <summary>仅限制本进程一个租户账户的在途写入。等待者和持有者共同保护条目寿命。</summary>
sealed class AccountGate(int capacity)
{
    private readonly ConcurrentDictionary<(long Tenant, long Account), Entry> _entries = new();
    public int Count => _entries.Count;

    /// <summary>每键一个许可，最后一个引用离开后禁止陈旧引用再次加入。</summary>
    private sealed class Entry
    {
        public readonly SemaphoreSlim Slot = new(1, 1);
        public int Users;
        public bool Retired;
    }

    /// <summary>正常结束、取消与异常均由持有者归还许可，重复释放无效果。</summary>
    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    public async Task<IDisposable> Enter((long Tenant, long Account) key, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Entry entry;
        while (true)
        {
            entry = _entries.GetOrAdd(key, _ => new Entry());
            lock (entry)
            {
                if (entry.Retired) continue;
                if (entry.Users >= capacity + 1) throw new QueueFullException();
                entry.Users++;
                break;
            }
        }
        void Leave(bool held)
        {
            lock (entry)
            {
                if (held) entry.Slot.Release();
                if (--entry.Users != 0) return;
                entry.Retired = true;
                _entries.TryRemove(key, out _);
                entry.Slot.Dispose();
            }
        }
        try
        {
            if (!await entry.Slot.WaitAsync(timeout, ct)) throw new TimeoutException("等待写入超时");
            return new Lease(() => Leave(true));
        }
        catch
        {
            Leave(false);
            throw;
        }
    }
}
