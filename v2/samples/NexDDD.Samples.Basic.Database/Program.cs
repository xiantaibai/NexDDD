using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using Npgsql;

if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("请使用 eng/with-database.sh postgres 运行示例。");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
};
var services = new ServiceCollection();
services.AddNexDDD().AddEntityFrameworkCore<ProductsContext>(o => o.UseNpgsql(connection.ConnectionString));
await using var host = services.BuildServiceProvider(true);
await using var scope = host.CreateAsyncScope();
var sp = scope.ServiceProvider;
var db = sp.GetRequiredService<ProductsContext>();
await db.Database.EnsureCreatedAsync();
var products = sp.GetRequiredService<IRepository<Product, long>>();
await products.AddRangeAsync([new Product(1, "表", 20), new Product(2, "电表", 80), new Product(3, "电池", 5)]);
await db.SaveChangesAsync();
db.ChangeTracker.Clear();
var first = await products.GetAsync(1);
first.Rename("水表");
products.Update(first);
await db.SaveChangesAsync();

var matching = sp.GetRequiredService<ILinqQuery<Product>>().Query().WhereIf(true, p => p.Price >= 20);
var rows = matching.OrderBy(p => p.Price).ThenBy(p => p.Id).Select(p => new { p.Id, p.Name });
var page = await rows.ToPageAsync(1, 1);
var next = await rows.ToSliceAsync(2, 1);
var sum = await matching.SumAsync(p => p.Price);
if (page.Total != 2 || page.Items.Single().Name != "水表" || next.Items.Single().Name != "电表" || next.HasMore || sum != 100)
    throw new InvalidOperationException("筛选、分页或汇总结果不一致。");
products.Remove(first);
await db.SaveChangesAsync();
if (await products.AnyAsync(p => p.Id == 1))
    throw new InvalidOperationException("商品未删除。");
Console.WriteLine($"已验证商品增删改查，筛选命中 {page.Total} 项，价格合计 {sum}。");

/// <summary>配置示例商品的标识和金额精度。</summary>
internal sealed class ProductsContext(DbContextOptions<ProductsContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Product>().Property(p => p.Price).HasPrecision(18, 2);
        model.ConfigureNexDDD();
    }
}

/// <summary>维护示例商品的非空名称，价格在创建时指定。</summary>
internal sealed class Product(long id, string name, decimal price) : AggregateRoot(id)
{
    public string Name { get; private set; } = name;
    public decimal Price { get; private set; } = price;
    public void Rename(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Name = value.Trim();
    }
}
