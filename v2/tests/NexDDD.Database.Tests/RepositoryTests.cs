using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;

namespace NexDDD.Database.Tests;

/// <summary>在真实关系数据库上验证聚合写入、普通实体读取和字段保护。</summary>
public sealed class RepositoryTests
{
    [DatabaseFact]
    public async Task TwoAggregatesShareOneContextAndWritesRequireSave()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddEntityFrameworkCore<Shop>(TestDatabase.Configure);
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var context = sp.GetRequiredService<Shop>();
        await TestDatabase.CreateSchemaAsync(context);
        var items = sp.GetRequiredService<IRepository<Item, long>>();
        var categories = sp.GetRequiredService<IRepository<Category, Guid>>();
        var categoryId = Guid.NewGuid();
        await categories.AddAsync(new Category(categoryId));
        await items.AddRangeAsync([new Item(7, "原名"), new Item(8, "备品")]);
        context.Add(new Line(51));
        Assert.Equal(0, await items.CountAsync(_ => true));
        Assert.Equal(4, await context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        var read = sp.GetRequiredService<IReadRepository<Item, long>>();
        var detached = await read.GetAsync(7);
        Assert.Equal(2, (await read.FindManyAsync([7L, 8L, 8L])).Count);
        Assert.Equal(51, (await sp.GetRequiredService<IReadRepository<Line, long>>().GetAsync(51)).Id);
        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Throws<InvalidOperationException>(() => items.Update(detached));
        Assert.Throws<InvalidOperationException>(() => items.Remove(detached));
        Assert.Equal(categoryId, (await categories.GetAsync(categoryId)).Id);
        var item = await items.GetAsync(7);
        item.Rename("新名");
        items.Update(item);
        Assert.Equal("原名", (await read.GetAsync(7)).Name);
        Assert.False(context.Entry(item).Property(x => x.Protected).IsModified);
        Assert.Equal(1, await context.SaveChangesAsync());
        Assert.Equal("新名", (await read.GetAsync(7)).Name);
        Assert.Equal("只读", (await read.GetAsync(7)).Protected);
        Assert.Throws<InvalidOperationException>(() => items.Update(item, 4));
        items.Remove(item);
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<EntityNotFoundException>(() => read.GetAsync(7));

        await items.AddRangeAsync([new Item(9, "备品"), new Item(10, "封存")]);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.True(await read.AnyAsync());
        Assert.Equal(3, await read.CountAsync());
        Assert.Null(await read.SingleOrDefaultAsync(row => row.Name == "不存在"));
        Assert.Equal(10, (await read.SingleOrDefaultAsync(row => row.Name == "封存"))!.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => read.SingleOrDefaultAsync(row => row.Name == "备品"));
        Assert.Empty(context.ChangeTracker.Entries());
        var tracked = await items.ListAsync(row => row.Name == "备品");
        Assert.Equal(2, tracked.Count);
        foreach (var row in tracked) row.Rename("维护");
        items.UpdateRange(tracked);
        Assert.False(await read.AnyAsync(row => row.Name == "维护"));
        Assert.Equal(2, await context.SaveChangesAsync());
        Assert.Equal(2, await read.CountAsync(row => row.Name == "维护"));
        var archived = await items.GetAsync(10);
        archived.Rename("跟踪生效");
        // 故意漏调 Update，证明不能将显式声明用作写入保护。
        Assert.Equal(1, await context.SaveChangesAsync());
        Assert.Equal("跟踪生效", (await read.GetAsync(10)).Name);
        items.RemoveRange(tracked);
        await items.RemoveByIdAsync(10L);
        Assert.Equal(3, await read.CountAsync());
        Assert.Equal(3, await context.SaveChangesAsync());
        Assert.False(await read.AnyAsync());
        await Assert.ThrowsAsync<EntityNotFoundException>(() => items.RemoveByIdAsync(10L));
    }

    /// <summary>使用测试专属表映射两类聚合和一种普通明细。</summary>
    private sealed class Shop(DbContextOptions<Shop> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Item>();
            model.Entity<Category>();
            model.Entity<Line>();
            model.ConfigureNexDDD();
        }
    }

    /// <summary>允许改名，保留外部输入不能修改的字段。</summary>
    private sealed class Item(long id, string name) : AggregateRoot(id)
    {
        public string Name { get; private set; } = name;
        public string Protected { get; private set; } = "只读";
        public void Rename(string value) => Name = value;
    }

    /// <summary>验证不继承框架基类的聚合能够使用默认写仓储。</summary>
    private sealed record Category(Guid Id) : IAggregateRoot<Guid>;

    /// <summary>验证普通明细使用默认只读仓储。</summary>
    private sealed class Line(long id) : Entity(id);
}
