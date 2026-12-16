using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Locking;
using StackExchange.Redis;

namespace NexDDD.Provider.Redis;

/// <summary>在 Redis 内原子比较指纹、所有者和期限，处理中占位保留到明确释放或接管。</summary>
[StoreTransaction(false)]
internal sealed class RedisExecutions(IConnectionMultiplexer redis, TimeProvider clock) : IIdempotencyStore, IIdempotencyRecovery
{
    private IDatabase Db => redis.GetDatabase();
    public bool Transactional => false;
    private static RedisKey Key(string key) => "nexddd:execution:" + key;

    private const string Claim = """
        if redis.call('exists',KEYS[1]) == 1 then
            local state = redis.call('hmget',KEYS[1],'fingerprint','until','done')
            local active = tonumber(state[2]) > tonumber(ARGV[4])
            if (state[3] == '0' or active) and state[1] ~= ARGV[2] then return 'Conflict' end
            if active then
                if state[3] == '1' then return 'Completed' end
                return 'Processing'
            end
            if state[3] == '0' and ARGV[5] ~= '1' then return 'Uncertain' end
        end
        redis.call('hset',KEYS[1],'owner',ARGV[1],'fingerprint',ARGV[2],'until',ARGV[3],'done','0')
        redis.call('persist',KEYS[1])
        return 'Acquired'
        """;
    private const string Complete = """
        if redis.call('hget',KEYS[1],'owner') ~= ARGV[1] or redis.call('hget',KEYS[1],'done') ~= '0' then return 0 end
        redis.call('hset',KEYS[1],'until',ARGV[2],'done','1')
        redis.call('pexpire',KEYS[1],ARGV[3])
        return 1
        """;
    private const string Release = """
        if redis.call('hget',KEYS[1],'owner') == ARGV[1] and redis.call('hget',KEYS[1],'done') == '0' then
            return redis.call('del',KEYS[1])
        end
        return 0
        """;

    private const string Resolve = """
        local current = redis.call('hmget',KEYS[1],'owner','fingerprint','until','done')
        if current[1] ~= ARGV[1] or current[2] ~= ARGV[2] or current[3] ~= ARGV[3] or current[4] ~= '0' then return 0 end
        if ARGV[4] == '0' then return redis.call('del',KEYS[1]) end
        redis.call('hset',KEYS[1],'until',ARGV[5],'done','1')
        redis.call('pexpire',KEYS[1],ARGV[6])
        return 1
        """;

    public async Task<bool> ResolveAsync(ExecutionRecord observed, VerifiedOutcome outcome, TimeSpan retention, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (observed.Completed || observed.Until > now) return false;
        if (!Enum.IsDefined(outcome) || retention <= TimeSpan.Zero)
            throw new ArgumentException("必须明确核实结果并指定正值保留期。");
        var applied = await Db.ScriptEvaluateAsync(Resolve, [Key(observed.Key)],
            [observed.Owner, observed.Fingerprint is null ? "-" : "+" + observed.Fingerprint,
                observed.Until.ToUnixTimeMilliseconds(), outcome == VerifiedOutcome.NoEffect ? 0 : 1,
                (now + retention).ToUnixTimeMilliseconds(), (long)Math.Ceiling(retention.TotalMilliseconds)]);
        return (long)applied == 1;
    }

    public async Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = await Db.ScriptEvaluateAsync(Claim, [Key(claim.Key)],
            [claim.Owner, claim.Fingerprint is null ? "-" : "+" + claim.Fingerprint,
                claim.Until.ToUnixTimeMilliseconds(), clock.GetUtcNow().ToUnixTimeMilliseconds(), allowTakeover ? 1 : 0]);
        return Enum.Parse<ClaimStatus>(value.ToString());
    }

    public async Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fields = await Db.HashGetAsync(Key(key), ["owner", "fingerprint", "until", "done"]);
        if (fields[0].IsNull) return null;
        return new ExecutionRecord(key, fields[0].ToString(), fields[1] == "-" ? null : fields[1].ToString()[1..],
            DateTimeOffset.FromUnixTimeMilliseconds((long)fields[2]), fields[3] == "1");
    }

    public async Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ttl = Math.Max(1L, (long)Math.Ceiling((until - clock.GetUtcNow()).TotalMilliseconds));
        var applied = await Db.ScriptEvaluateAsync(Complete, [Key(claim.Key)], [claim.Owner, until.ToUnixTimeMilliseconds(), ttl]);
        if ((long)applied != 1) throw new IdempotencyException(ClaimStatus.LostOwnership);
    }

    public async Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Db.ScriptEvaluateAsync(Release, [Key(claim.Key)], [claim.Owner]);
    }
}

/// <summary>使用随机执行者持有单实例租约，续期超时、失败或所有者不匹配立即请求取消。</summary>
internal sealed class RedisLock(IConnectionMultiplexer redis, TimeProvider clock, IServiceProvider services) : IDistributedLock
{
    public async Task<ILockLease?> TryAcquireAsync(LockRule rule, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = "nexddd:lock:" + rule.Key(services.GetService<IOperationScope>()?.Key ?? "single");
        var owner = Guid.NewGuid().ToString("N");
        var db = redis.GetDatabase();
        var start = clock.GetTimestamp();
        if (!await db.LockTakeAsync(key, owner, rule.Lease)) return null;
        var lease = new Lease(db, key, owner, rule.Lease, clock, start, services.GetService<ILogger<RedisLock>>());
        if (ct.IsCancellationRequested || lease.Lost.IsCancellationRequested || clock.GetElapsedTime(start) >= rule.Lease)
        {
            await lease.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        return lease;
    }

    /// <summary>根据上次发送续约的单调时间估算剩余租期，释放前停止续约任务。</summary>
    private sealed class Lease : ILockLease
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _lost = new();
        private readonly Task _renewal;
        private readonly Func<Task> _release;
        private int _disposed;
        public CancellationToken Lost => _lost.Token;

        public Lease(IDatabase db, string key, string owner, TimeSpan duration, TimeProvider clock,
            long start, ILogger? logger)
        {
            _release = async () =>
            {
                try { await db.LockReleaseAsync(key, owner); }
                catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException) { logger?.LogWarning("释放资源锁失败，等待租期自然到期。"); }
            };
            _renewal = Renew();

            async Task Renew()
            {
                try
                {
                    while (true)
                    {
                        var wait = duration / 3 - clock.GetElapsedTime(start);
                        if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, _stop.Token);
                        _stop.Token.ThrowIfCancellationRequested();
                        var remaining = duration - clock.GetElapsedTime(start);
                        if (remaining <= TimeSpan.Zero) break;
                        start = clock.GetTimestamp();
                        if (!await db.LockExtendAsync(key, owner, duration).WaitAsync(remaining, clock, _stop.Token))
                            break;
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    // 无法确认续约结果也按失锁处理。
                }
                await _lost.CancelAsync();
                logger?.LogWarning("未能确认资源锁续约，已取消执行。");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await _stop.CancelAsync();
            try
            {
                await _renewal;
                await _release();
            }
            finally
            {
                _stop.Dispose();
                _lost.Dispose();
            }
        }
    }
}

/// <summary>由应用持有共享连接，按需分别登记幂等和锁服务。</summary>
public static class RedisExtensions
{
    public static INexDddBuilder AddRedisIdempotency(this INexDddBuilder builder, string? name = null) =>
        builder.AddIdempotency().RequireProvider<IConnectionMultiplexer>()
            .AddProvider<IIdempotencyStore, RedisExecutions>(name);

    public static INexDddBuilder AddRedisLock(this INexDddBuilder builder, string? name = null) =>
        builder.RequireProvider<IConnectionMultiplexer>().AddProvider<IDistributedLock, RedisLock>(name);
}
