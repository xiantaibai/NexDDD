using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>在一个宿主中交替写入共库和独库，验证事务边界及授权恢复。</summary>
public sealed class RoutingTests
{
    [DatabaseFact]
    public async Task SwitchDatabaseAndRestoreAfterFailureAndCancellation()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddMultiTenancy<Membership>(Lookup)
            .AddEntityFrameworkCore<RoutingDb>((sp, options) =>
                TestDatabase.ConfigureConnection(options, sp.GetRequiredService<IConnectionStringResolver>().Resolve("billing")));
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var tenant = sp.GetRequiredService<ITenantScope>();
        var current = sp.GetRequiredService<ICurrentContext>();
        var resolver = sp.GetRequiredService<IConnectionStringResolver>();
        var operations = sp.GetRequiredService<IOperationScope>();
        Assert.Throws<UnauthorizedAccessException>(() => resolver.Resolve("billing"));
        Assert.Throws<UnauthorizedAccessException>(() => operations.Key);
        Assert.Throws<UnauthorizedAccessException>(() => tenant.Change(TenantScope.For(1)));
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.User, "22"), "trace");
        Assert.Equal(22L, current.GetId<long>());
        Assert.Equal("trace", current.TraceId);
        Assert.Throws<UnauthorizedAccessException>(() => tenant.Change(TenantScope.Host));
        Assert.Throws<UnauthorizedAccessException>(() => tenant.Change(TenantScope.For(4)));
        using var initial = tenant.Change(TenantScope.For(2));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("missing"));
        Assert.Equal("tenant/2", operations.Key);
        bool createdShared = false, createdDedicated = false;
        foreach (var id in new[] { 1, 3, 2, 3, 1 })
        {
            await tenant.RunAsync(TenantScope.For(id), async (inner, ct) =>
            {
                var db = inner.GetRequiredService<RoutingDb>();
                Assert.Equal(id == 3 ? "nexddd_dedicated" : "nexddd_test", db.Database.GetDbConnection().Database);
                if (id == 1 && !createdShared || id == 3 && !createdDedicated)
                {
                    await TestDatabase.CreateSchemaAsync(db);
                    if (id == 1) createdShared = true;
                    else createdDedicated = true;
                }
                Assert.Equal(id, current.RequireId());
                await using var unit = await inner.GetRequiredService<IUnitOfWorkManager>().BeginAsync(ct);
                var other = TenantScope.For(id == 1 ? 3 : 1);
                Assert.Throws<InvalidOperationException>(() => tenant.Change(other));
                await Assert.ThrowsAsync<InvalidOperationException>(() => tenant.RunAsync(other, (_, _) => Task.CompletedTask, ct));
                db.Add(new Visit { Target = id });
                await unit.CompleteAsync(ct);
            });
            Assert.Equal(2, current.RequireId());
        }

        await Assert.ThrowsAsync<IOException>(() => tenant.RunAsync(TenantScope.For(1), (_, _) => throw new IOException()));
        Assert.Equal(2, current.RequireId());
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tenant.RunAsync(TenantScope.For(3), (_, ct) =>
        {
            cancel.Cancel();
            return Task.FromCanceled(ct);
        }, cancel.Token));
        Assert.Equal(2, current.RequireId());
        foreach (var id in new[] { 1, 3 })
            await tenant.RunAsync(TenantScope.For(id), async (inner, ct) =>
            {
                var visits = inner.GetRequiredService<RoutingDb>().Set<Visit>();
                Assert.Equal(id == 3 ? [3, 3] : new[] { 1, 1, 2 },
                    await visits.OrderBy(v => v.Target).Select(v => v.Target).ToArrayAsync(ct));
            });
    }


    internal static string? Lookup(TenantScope target, string source) => source != "billing" ? null : target.Id switch
    {
        1 or 2 => TestDatabase.Connection(),
        3 => TestDatabase.Connection("nexddd_dedicated"),
        _ => null
    };

    /// <summary>授权测试员工在三个已知租户内工作。</summary>
    internal sealed class Membership : ITenantAccess
    {
        public bool CanEnter(Actor actor, TenantScope target) =>
            actor is { Kind: ActorKind.User, Id: "22" } && target.Id is 1 or 2 or 3;
    }

    /// <summary>用不带业务过滤的测试表直接核对数据库路由。</summary>
    private sealed class RoutingDb(DbContextOptions<RoutingDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => model.Entity<Visit>();
    }

    /// <summary>记录独立作用域实际访问的目标，供复核物理连接。</summary>
    private sealed class Visit
    {
        public int Id { get; set; }
        public int Target { get; set; }
    }
}
