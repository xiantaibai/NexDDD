using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Caching;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;

namespace NexDDD.Database.Tests;

/// <summary>从同一数据库执行列表、导出与汇总，分别验证两个官方缓存接口的可见范围和撤权行为。</summary>
public sealed class CacheTests
{
    /// <summary>便捷注册只启用本机缓存，重复授权提供程序必须报错，缓存命中也要立即反映撤权。</summary>
    [Fact]
    public async Task MemoryCacheRequiresExplicitAccessAndChecksEveryHit()
    {
        var services = new ServiceCollection();
        var builder = services.AddNexDDD();
        Assert.Same(builder, builder.AddMemoryCaching<Access>());
        Assert.Contains("NEX1102", Assert.Throws<InvalidOperationException>(() => builder.AddMemoryCaching<Access>()).Message);
        await using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        Assert.Null(sp.GetService<Microsoft.Extensions.Caching.Distributed.IDistributedCache>());
        var cache = sp.GetRequiredService<ScopedCache>();
        var calls = 0;
        // 相同权限重复读取同一资源，只应向数据源请求一次。
        Task<int> Read() => cache.ReadAsync("blog", "42", TimeSpan.FromMinutes(1), _ => Task.FromResult(++calls));
        Assert.Equal(1, await Read());
        Assert.Equal(1, await Read());
        Assert.IsType<Access>(sp.GetRequiredService<ICacheAccess>()).Allowed = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Read);
        Assert.Equal(1, calls);
    }

    /// <summary>对真实数据库的列表、导出和汇总比较两种缓存接口的隔离边界。</summary>
    [DatabaseFact]
    public async Task T14ListExportAndTotalRespectVisibility()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddDistributedMemoryCache();
        services.AddScoped<ScopedCache>();
        services.AddScoped<Access>();
        services.AddScoped<ICacheAccess>(sp => sp.GetRequiredService<Access>());
        services.AddScoped<IDataRule<Sale>>(sp => sp.GetRequiredService<Access>());
        services.AddNexDDD().AddMultiTenancy<Membership>((_, _) => TestDatabase.Connection())
            .AddEntityFrameworkCore<ReportDb>(TestDatabase.Configure);
        await using var host = services.BuildServiceProvider(true);
        await using var outer = host.CreateAsyncScope();
        var actors = host.GetRequiredService<IActorScope>();
        var tenant = outer.ServiceProvider.GetRequiredService<ITenantScope>();
        using (actors.Enter(new Actor(ActorKind.System, "import")))
        {
            foreach (var id in new[] { 1, 2 })
                await tenant.RunAsync(TenantScope.For(id), async (sp, ct) =>
                {
                    var db = sp.GetRequiredService<ReportDb>();
                    if (id == 1) await TestDatabase.CreateSchemaAsync(db);
                    db.AddRange(new Sale(id * 100 + 1) { Region = 1, Amount = 10 * id },
                        new Sale(id * 100 + 2) { Region = 2, Amount = 50 * id });
                    await db.SaveChangesAsync(ct);
                });
        }
        foreach (var distributed in new[] { false, true })
        {
            foreach (var (id, user, region) in new[] { (1, "a", 1), (1, "b", 2), (2, "a", 1) })
            {
                using var actor = actors.Enter(new Actor(ActorKind.User, user));
                await tenant.RunAsync(TenantScope.For(id), async (sp, ct) =>
                {
                    var rights = sp.GetRequiredService<Access>();
                    rights.Region = region;
                    var cache = sp.GetRequiredService<ScopedCache>();
                    var query = sp.GetRequiredService<ILinqQuery<Sale>>();
                    var ttl = TimeSpan.FromMinutes(2);
                    var calls = 0;
                    async Task<int[]> List(string mode) => await cache.ReadAsync(mode, "all", ttl, token =>
                    {
                        calls++;
                        return query.Query().Select(x => x.Amount).ToArrayAsync(token);
                    }, distributed, ct);
                    Task<int> Sum() => cache.ReadAsync("total", "all", ttl, token =>
                        query.Query().SumAsync(x => x.Amount, token), distributed, ct);
                    var amount = (region == 1 ? 10 : 50) * id;
                    Assert.Equal([amount], await List("list"));
                    Assert.Equal([amount], await List("export"));
                    Assert.Equal(amount, await Sum());
                    (await List("list"))[0] = 0;
                    Assert.Equal([amount], await List("list"));
                    Assert.Equal(2, calls);
                    rights.Region = 3 - region;
                    Assert.Equal(60 * id - amount, await Sum());
                    Assert.Equal([60 * id - amount], await List("list"));
                    rights.Revision++;
                    await List("list");
                    Assert.Equal(4, calls);
                    rights.Allowed = false;
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => List("list"));
                });
            }
        }
    }

    /// <summary>限定报表测试授权的身份及可用租户。</summary>
    private sealed class Membership : ITenantAccess
    {
        /// <summary>仅允许已识别主体访问两个隔离的测试租户。</summary>
        public bool CanEnter(Actor actor, TenantScope target) => actor.Kind != ActorKind.Anonymous && target.Id is 1 or 2;
    }

    /// <summary>对数据库过滤和缓存授权使用同一份服务端区域信息。</summary>
    private sealed class Access(ICurrentUser current) : ICacheAccess, IDataRule<Sale>
    {
        /// <summary>控制当前请求是否可以读取数据。</summary>
        public bool Allowed { get; set; } = true;
        /// <summary>当前用户可见的报表区域。</summary>
        public int Region { get; set; }
        /// <summary>授权策略版本，变化后不能复用旧结果。</summary>
        public int Revision { get; set; }
        /// <summary>将可见范围翻译成数据库查询条件。</summary>
        public Expression<Func<Sale, bool>> Read => x => Allowed && x.Region == Region;
        /// <summary>仅系统导入时允许写入销售数据。</summary>
        public Expression<Func<Sale, bool>> Write => x => current.Actor.Kind == ActorKind.System;
        /// <summary>返回缓存隔离所需的区域和版本，撤权时抛出未授权异常。</summary>
        public ValueTask<CacheVisibility> AuthorizeAsync(string resource, CancellationToken ct) => Allowed
            ? ValueTask.FromResult(new CacheVisibility($"region/{Region}", $"v{Revision}")) : throw new UnauthorizedAccessException();
    }

    /// <summary>将同租户不同区域的销售记录存储在一张共享报表表中。</summary>
    private sealed class ReportDb(DbContextOptions<ReportDb> options, ICurrentContext current) : TenantDbContext(options, current)
    {
        /// <summary>把销售记录和当前租户规则关联到隔离测试模型。</summary>
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Sale>();
            model.ConfigureNexDDD(this);
        }
    }

    /// <summary>用不同金额区分统计结果的归属。</summary>
    private sealed class Sale(long id) : AggregateRoot(id), IHasTenant
    {
        /// <summary>业务数据归属的租户编号。</summary>
        public long? TenantId { get; private set; }
        /// <summary>用于核对汇总隔离的销售金额。</summary>
        public int Amount { get; init; }
        /// <summary>用于核对数据权限的区域编号。</summary>
        public int Region { get; init; }
    }
}
