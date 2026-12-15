using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using Xunit.Abstractions;

namespace NexDDD.Database.Tests;

/// <summary>在共库和独库复核伪造归属、部分越界、回收站、组织限制以及平台只读查询。</summary>
public sealed class IsolationTests(ITestOutputHelper output)
{
    [DatabaseFact]
    public async Task T08VerifyTenantAndOrganizationInWritePredicates()
    {
        var sql = new List<string>();
        var services = new ServiceCollection();
        services.AddScoped<IDataRule<Invoice>, Region>();
        services.AddScoped<IExtendedReadAccess, Grants>();
        services.AddNexDDD().AddMultiTenancy<Grants>((scope, _) =>
                TestDatabase.Connection(scope.Id == 3 ? "nexddd_separate" : "nexddd_test"))
            .AddEntityFrameworkCore<Billing>((sp, o) =>
            {
                TestDatabase.ConfigureConnection(o, sp.GetRequiredService<IConnectionStringResolver>().Resolve("billing"));
                o.LogTo(sql.Add, [RelationalEventId.CommandExecuted]);
            });
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        using var identity = host.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "billing"));
        foreach (var id in new[] { 1, 3, 2 })
            await tenant.RunAsync(TenantScope.For(id), async (sp, ct) =>
            {
                var db = sp.GetRequiredService<Billing>();
                if (id != 2) await TestDatabase.CreateSchemaAsync(db);
                IEnumerable<int> keys = id == 1 ? Enumerable.Range(1, 98) : id == 3 ? [1] : [99, 100];
                db.AddRange(keys.Select(key => new Invoice(key)));
                db.Add(new ArchivedItem(id));
                db.Add(new Invoice(200 + id) { TenantId = id });
                await db.SaveChangesAsync(ct);
                Assert.All(db.ChangeTracker.Entries<Invoice>(), x => Assert.Equal(id, x.Entity.TenantId));
                db.ChangeTracker.Clear();
                db.Add(new Invoice(500) { TenantId = 7 });
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync(ct));
            });

        await tenant.RunAsync(TenantScope.For(1), async (sp, ct) =>
        {
            var db = sp.GetRequiredService<Billing>();
            var read = sp.GetRequiredService<IReadRepository<Invoice, long>>();
            var write = sp.GetRequiredService<IRepository<Invoice, long>>();
            var bulk = sp.GetRequiredService<IBulkRepository<Invoice, long>>();
            var extra = sp.GetRequiredService<IRestrictedReader<Invoice>>();
            Assert.Equal(99, await read.CountAsync(_ => true, ct));
            Assert.Null(await read.FindAsync(99, ct));
            Assert.Throws<InvalidOperationException>(() => write.Update(new Invoice(99) { TenantId = 1 }));
            var target = await write.GetAsync(1, ct);
            target.TenantId = 2;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            db.Remove(new ArchivedItem(2) { TenantId = 1 });
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            db.Remove(await db.Set<ArchivedItem>().SingleAsync(ct));
            Assert.Equal(1, await db.SaveChangesAsync(ct));
            var fake = new Invoice(99) { TenantId = 1, Version = 1, Amount = 888 };
            db.Update(fake);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            db.Remove(fake);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            db.Add(new Invoice(501) { Department = 2 });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => extra.AcrossAsync([1, 2], x => x.Id, ct));
            await Assert.ThrowsAsync<BulkWriteException>(() => bulk.UpdateByIdsAsync(
                Enumerable.Range(1, 100).Select(x => (long)x), x => x.Amount, 80, 1, ct));
            Assert.Equal(98, await read.CountAsync(x => x.Id <= 100 && x.Amount == 0 && x.Version == 1, ct));
            Assert.Equal(98, await bulk.UpdateWhereAsync(x => x.Id <= 100, x => x.Amount, 10, 1, ct));
            Assert.Equal(1, await bulk.DeleteByIdsAsync([201], 1, ct));
            Assert.Equal([201L], await extra.DeletedAsync(x => x.Id, ct));
            using var changed = tenant.Change(TenantScope.For(3));
            Assert.Throws<UnauthorizedAccessException>(() => sp.GetRequiredService<ILinqQuery<Invoice>>().Query());
        });
        await tenant.RunAsync(TenantScope.For(2), async (sp, ct) =>
        {
            var repository = sp.GetRequiredService<IRepository<Invoice, long>>();
            var db = sp.GetRequiredService<Billing>();
            Assert.Equal(2, (await db.Set<ArchivedItem>().SingleAsync(ct)).TenantId);
            var own = await repository.GetAsync(202, ct);
            repository.Remove(own);
            await db.SaveChangesAsync(ct);
            Assert.Equal(2, own.Version);
            Assert.True(own.IsDeleted);
            Assert.Equal(2, await repository.CountAsync(x => x.Amount == 0 && x.Version == 1, ct));
            Assert.Equal([202L], await sp.GetRequiredService<IRestrictedReader<Invoice>>().DeletedAsync(x => x.Id, ct));
        });

        await tenant.RunAsync(TenantScope.For(3), async (sp, ct) =>
        {
            var query = sp.GetRequiredService<ILinqQuery<Invoice>>();
            Assert.Equal(2, await query.Query().CountAsync(x => x.Amount == 0, ct));
        });
        await tenant.RunAsync(TenantScope.Host, async (sp, ct) =>
        {
            var extra = sp.GetRequiredService<IRestrictedReader<Invoice>>();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => extra.AcrossAsync([1, 3], x => x.Id, ct));
            var all = await extra.AcrossAsync([1, 2], x => new { x.TenantId, x.Amount, x.Version }, ct);
            Assert.Equal(100, all.Count);
            Assert.Equal(98, all.Count(x => x.TenantId == 1 && x.Amount == 10 && x.Version == 2));
            Assert.Equal(2, (await extra.AcrossAsync([2], x => x.Id, ct)).Count);
            var db = sp.GetRequiredService<Billing>();
            db.Add(new Invoice(506) { TenantId = 2 });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync(ct));
        });

        var deletes = sql.Where(s => s.Contains("DELETE FROM") && s.Contains("ArchivedItem")).ToArray();
        Assert.Equal(2, deletes.Length);
        Assert.All(deletes, s => Assert.Contains("TenantId", s.Split("WHERE").Last()));
        var updates = sql.Where(s => s.Contains("UPDATE ") && s.Contains("Invoice")).ToArray();
        Assert.True(updates.Length >= 6);
        foreach (var update in updates)
        {
            var predicate = update.Split("WHERE").Last();
            foreach (var column in new[] { "TenantId", "Department", "IsDeleted", "Version" })
                Assert.Contains(column, predicate);
        }
        output.WriteLine(updates[0]);
        output.WriteLine(updates.First(VersionSql.IncrementsVersion));
    }

    /// <summary>授权服务查询共库中的指定租户，独库只能进入单独范围。</summary>
    private sealed class Grants : ITenantAccess, IExtendedReadAccess
    {
        public bool CanEnter(Actor actor, TenantScope target) => actor == new Actor(ActorKind.Service, "billing")
            && (target == TenantScope.Host || target.Id is 1 or 2 or 3);
        public bool CanReadDeleted(Type entity) => entity == typeof(Invoice);
        public bool CanReadSharedTenant(Type entity, long tenantId) => entity == typeof(Invoice) && tenantId is 1 or 2;
    }

    /// <summary>显式区分读写范围，部门一可写，部门二只能读取。</summary>
    private sealed class Region : IDataRule<Invoice>
    {
        public Expression<Func<Invoice, bool>> Read => row => row.Department <= 2;
        public Expression<Func<Invoice, bool>> Write => row => row.Department == 1;
    }

    /// <summary>演示租户上下文绑定及数据权限条件的原值保护。</summary>
    private sealed class Billing(DbContextOptions<Billing> options, ICurrentContext current) : TenantDbContext(options, current)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<ArchivedItem>();
            model.Entity<Invoice>().Property(x => x.Department).IsConcurrencyToken();
            model.ConfigureNexDDD(this);
        }
    }

    /// <summary>核对无版本的物理删除也具备数据库租户条件。</summary>
    private sealed class ArchivedItem(long id) : AggregateRoot(id), IHasTenant
    {
        public long? TenantId { get; set; }
    }

    /// <summary>组合租户、部门、版本和软删除字段以核对生成的写入谓词。</summary>
    private sealed class Invoice(long id) : AggregateRoot(id), IHasTenant, IHasVersion, ISoftDelete
    {
        public long? TenantId { get; set; }
        public long Version { get; set; }
        public bool IsDeleted { get; private set; }
        public int Department { get; set; } = 1;
        public int Amount { get; set; }
    }
}
