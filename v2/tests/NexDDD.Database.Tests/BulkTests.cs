using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;
using Xunit.Abstractions;

namespace NexDDD.Database.Tests;

/// <summary>核对批量写的真实影响行数、版本、事务以及普通聚合事件的独立性。</summary>
public sealed class BulkTests(ITestOutputHelper output)
{
    [DatabaseFact]
    public async Task PartialIdsRollbackAndConditionalWritesAdvanceVersions()
    {
        var services = new ServiceCollection();
        services.AddScoped<List<long>>();
        var sql = new List<string>();
        services.AddNexDDD().AddHandler<Observe>().AddEntityFrameworkCore<Inventory>(o =>
        {
            TestDatabase.Configure(o);
            o.LogTo(sql.Add, [RelationalEventId.CommandExecuted]);
        });
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<Inventory>();
        await TestDatabase.CreateSchemaAsync(db);
        db.AddRange(Enumerable.Range(1, 4).Select(id => new Stock(id)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var bulk = sp.GetRequiredService<IBulkRepository<Stock, long>>();
        var read = sp.GetRequiredService<IReadRepository<Stock, long>>();
        await using (var batch = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
        {
            await sp.GetRequiredService<IRepository<Stock, long>>().AddRangeAsync([new Stock(8), new Stock(9)]);
            await batch.SaveChangesAsync();
            Assert.Equal(2, await read.CountAsync(x => x.Id >= 8));
            Assert.Empty(sp.GetRequiredService<List<long>>());
        }
        Assert.False(await read.AnyAsync(x => x.Id >= 8));
        Assert.Equal(0, await bulk.DeleteByIdsAsync([]));
        var pending = new Stock(55);
        db.Add(pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.DeleteByIdsAsync([1]));
        Assert.Equal(EntityState.Added, db.Entry(pending).State);
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<ArgumentException>(() => bulk.UpdateByIdsAsync([1], x => x.Id, 88L));
        await Assert.ThrowsAsync<ArgumentException>(() => bulk.UpdateByIdsAsync([1], x => x.Version, 88L));
        await Assert.ThrowsAsync<BulkWriteException>(() => bulk.UpdateByIdsAsync([1, 2, 77], x => x.Quantity, 8));
        Assert.Equal(0, (await read.GetAsync(1)).Quantity);
        Assert.Equal(2, await bulk.UpdateByIdsAsync([2, 1, 1], x => x.Quantity, 7, 1));
        Assert.Equal(2, (await read.GetAsync(1)).Version);
        Assert.Equal(0, await bulk.UpdateWhereAsync(x => x.Id == 2, x => x.Quantity, 8, 1));
        await Assert.ThrowsAsync<BulkWriteException>(() => bulk.DeleteByIdsAsync([2, 3], 1));
        Assert.True(await read.AnyAsync(x => x.Id == 3));

        var manager = sp.GetRequiredService<IUnitOfWorkManager>();
        await using (var unit = await manager.BeginAsync())
        {
            var aggregate = await sp.GetRequiredService<IRepository<Stock, long>>().GetAsync(4);
            aggregate.Increment();
            Assert.Equal(2, await bulk.UpdateWhereAsync(x => x.Id <= 2, x => x.Quantity, 9));
            await unit.CompleteAsync();
        }
        Assert.Equal([4L], sp.GetRequiredService<List<long>>());
        Assert.Equal(3, (await read.GetAsync(2)).Version);
        Assert.Equal(1, await bulk.DeleteWhereAsync(x => x.Id == 3));

        await using (var unit = await manager.BeginAsync())
        {
            await sp.GetRequiredService<IRepository<Stock, long>>().GetAsync(4);
            await Assert.ThrowsAsync<InvalidOperationException>(() => bulk.DeleteByIdsAsync([4]));
            Assert.True(unit.IsRollbackOnly);
        }

        await using var fresh = host.CreateAsyncScope();
        var other = fresh.ServiceProvider.GetRequiredService<IReadRepository<Stock, long>>();
        Assert.Equal(3, await other.CountAsync(_ => true));
        Assert.Equal(9, (await other.GetAsync(1)).Quantity);
        Assert.Equal("Anonymous", (await other.GetAsync(1)).ModifiedBy);
        var audit = fresh.ServiceProvider.GetRequiredService<Inventory>().Set<AuditEntry>();
        Assert.Equal(2, await audit.CountAsync(x => x.Action == "BulkUpdate" && x.Affected == 2));
        Assert.Equal(1, await audit.CountAsync(x => x.Action == "BulkDelete" && x.Affected == 1));
        var update = sql.First(text => text.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && VersionSql.IncrementsVersion(text));
        Assert.Contains("WHERE", update, StringComparison.OrdinalIgnoreCase);
        output.WriteLine(update);
    }

    /// <summary>只有普通领域操作才记录库存变化事实。</summary>
    private sealed class Stock(long id) : AuditedAggregateRoot<long>(id), IHasVersion
    {
        public int Quantity { get; private set; }
        public long Version { get; private set; }
        public void Increment()
        {
            Quantity++;
            Raise(new Incremented(Id));
        }
    }

    /// <summary>记录单项库存调整的对象。</summary>
    private sealed record Incremented(long Id) : IDomainEvent;

    /// <summary>追踪保存前真正分发的领域事实。</summary>
    private sealed class Observe(List<long> ids) : IDomainEventHandler<Incremented>
    {
        public Task HandleAsync(Incremented item, CancellationToken ct)
        {
            ids.Add(item.Id);
            return Task.CompletedTask;
        }
    }

    /// <summary>为集合操作建立独立的库存表。</summary>
    private sealed class Inventory(DbContextOptions<Inventory> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Stock>();
            model.ConfigureNexDDD();
            model.AuditChanges<Stock>(nameof(Stock.Quantity));
            model.Entity<AuditEntry>().ToTable("StockAudit");
        }
    }
}
