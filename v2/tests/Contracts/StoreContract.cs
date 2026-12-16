using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Tests.Contracts;

/// <summary>同一组请求验证不同存储的超时、竞争、条件完成与保留期语义。</summary>
internal static class StoreContract
{
    internal static async Task Run(INexDddBuilder builder)
    {
        var clock = new Clock();
        builder.Services.AddSingleton<TimeProvider>(clock);
        await using var host = builder.Services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetProvider<IIdempotencyStore>();
        var key = Guid.NewGuid().ToString("N");
        var first = new ExecutionRecord(key, "initial", "original", clock.Now.AddMinutes(1), false);
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(first, false, default));
        clock.Now = first.Until;
        Assert.Equal(ClaimStatus.Conflict, await store.ClaimAsync(first with { Fingerprint = null }, true, default));
        Assert.Equal(ClaimStatus.Uncertain, await store.ClaimAsync(first, false, default));
        var contenders = Enumerable.Range(1, 6).Select(i => first with
            { Owner = $"contender{i}", Until = clock.Now.AddMinutes(3) }).ToArray();
        var outcomes = await Task.WhenAll(contenders.Select(async claim =>
        {
            await using var attempt = host.CreateAsyncScope();
            return await attempt.ServiceProvider.GetProvider<IIdempotencyStore>().ClaimAsync(claim, true, default);
        }));
        Assert.Single(outcomes, x => x == ClaimStatus.Acquired);
        Assert.All(outcomes.Where(x => x != ClaimStatus.Acquired), x => Assert.Equal(ClaimStatus.Processing, x));
        var winner = contenders[Array.IndexOf(outcomes, ClaimStatus.Acquired)];
        Assert.Equal(winner, await store.InspectAsync(key, default));
        await store.ReleaseAsync(first, default);
        var lost = await Assert.ThrowsAsync<IdempotencyException>(() => Finish(first));
        Assert.Equal(ClaimStatus.LostOwnership, lost.Status);
        await Finish(winner);
        await store.ReleaseAsync(winner, default);
        Assert.Equal(ClaimStatus.Completed, await store.ClaimAsync(first, true, default));
        var next = first with { Owner = "next", Fingerprint = null, Until = clock.Now.AddHours(2) };
        Assert.Equal(ClaimStatus.Conflict, await store.ClaimAsync(next, true, default));
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(next, false, default));
        Assert.Equal(next, await store.InspectAsync(key, default));
        Assert.Equal(ClaimStatus.Conflict, await store.ClaimAsync(first, true, default));
        await store.ReleaseAsync(winner, default);
        await Finish(next);
        Assert.Equal(ClaimStatus.Completed, await store.ClaimAsync(next, false, default));

        async Task Finish(ExecutionRecord claim)
        {
            await using var unit = store.Transactional ? await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync() : null;
            await store.CompleteAsync(claim, clock.Now.AddHours(1), default);
            if (unit != null) await unit.CompleteAsync();
        }
    }

    /// <summary>推进逻辑时间使已完成记录恰好到期，避免依赖物理清理时机。</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
