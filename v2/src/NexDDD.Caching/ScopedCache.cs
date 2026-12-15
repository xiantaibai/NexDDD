using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.Idempotency;

namespace NexDDD.Caching;

/// <summary>每次读取时由服务端核实资源授权，返回当前可见区域及权限版本。</summary>
public interface ICacheAccess
{
    ValueTask<CacheVisibility> AuthorizeAsync(string resource, CancellationToken ct);
}

/// <summary>将同一主体在不同数据范围或不同时期的读取结果分区。</summary>
public sealed record CacheVisibility(string Scope, string Revision);

/// <summary>用官方缓存保存独立序列化副本，缓存命中前仍重新校验权限和租户。</summary>
public sealed class ScopedCache(ICurrentContext current, ICacheAccess access, IServiceProvider services)
{
    public async Task<T> ReadAsync<T>(string resource, string arguments, TimeSpan lifetime,
        Func<CancellationToken, Task<T>> load, bool distributed = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        ct.ThrowIfCancellationRequested();
        var tenant = services.GetService<IOperationScope>()?.Key ?? "single";
        var visibility = await access.AuthorizeAsync(resource, ct);
        ArgumentException.ThrowIfNullOrWhiteSpace(visibility.Scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(visibility.Revision);
        var key = "nexddd:v2:" + IdempotencyRule.Digest(tenant, current.Actor.Kind.ToString(), current.Actor.Id ?? "",
            resource, arguments, typeof(T).AssemblyQualifiedName!, visibility.Scope, visibility.Revision);
        var shared = distributed ? services.GetRequiredService<IDistributedCache>() : null;
        var local = distributed ? null : services.GetRequiredService<IMemoryCache>();
        var bytes = shared is null ? local!.Get<byte[]>(key) : await shared.GetAsync(key, ct);
        if (bytes is not null) return JsonSerializer.Deserialize<T>(bytes)!;
        var value = await load(ct);
        bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (shared is null) local!.Set(key, bytes, lifetime);
        else await shared.SetAsync(key, bytes, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime }, ct);
        return value;
    }
}
