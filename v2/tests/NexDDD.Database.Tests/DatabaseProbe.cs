using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit.Abstractions;

namespace NexDDD.Database.Tests;

/// <summary>仅在隔离脚本分配真实数据库时运行数据库测试。</summary>
public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") is null)
            Skip = "请运行 eng/with-database.sh 选择真实的测试数据库。";
    }
}

/// <summary>构造仅访问本机随机端口的测试连接，避免读取生产连接配置。</summary>
internal static class TestDatabase
{
    public static string Engine => Environment.GetEnvironmentVariable("NEXDDD_ENGINE")!;

    public static void Configure(DbContextOptionsBuilder options) => ConfigureConnection(options, Connection());

    internal static void ConfigureConnection(DbContextOptionsBuilder options, string connection)
    {
        switch (Engine)
        {
            case "postgres": options.UseNpgsql(connection); break;
            case "mysql": options.UseMySQL(connection); break;
            case "sqlserver": options.UseSqlServer(connection); break;
            default: throw new InvalidOperationException("未知数据库。");
        }
    }

    internal static string Connection(string name = "nexddd_test", int? loopbackPort = null)
    {
        var port = loopbackPort ?? int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!);
        var password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD");
        ArgumentException.ThrowIfNullOrEmpty(password);
        var suffix = $"Database={name};Password={password}";
        switch (Engine)
        {
            case "postgres":
                return $"Host=127.0.0.1;Port={port};Username=postgres;{suffix}";
            case "mysql":
                return $"Server=127.0.0.1;Port={port};User ID=root;{suffix}";
            case "sqlserver":
                return $"Server=127.0.0.1,{port};User ID=sa;TrustServerCertificate=True;{suffix}";
            default:
                throw new InvalidOperationException("未选择隔离数据库。");
        }
    }

    public static async Task CreateSchemaAsync(DbContext context)
    {
        var creator = context.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync())
            await creator.CreateAsync();
        await creator.CreateTablesAsync();
    }
}

/// <summary>通过真实建表与新连接读取验证驱动、精度以及提交和回滚。</summary>
public sealed class DatabaseProbe(ITestOutputHelper output)
{
    [DatabaseFact]
    public async Task CreateRollbackAndCommit()
    {
        await using var db = new ProbeContext();
        await TestDatabase.CreateSchemaAsync(db);
        await db.Database.OpenConnectionAsync();
        output.WriteLine($"{db.Database.ProviderName} {db.Database.GetDbConnection().ServerVersion}");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Add(new Probe { Amount = 10.25m });
            Assert.Equal(1, await db.SaveChangesAsync());
            await tx.RollbackAsync();
        }

        await using var writer = new ProbeContext();
        Assert.False(await writer.Set<Probe>().AnyAsync());
        await using (var tx = await writer.Database.BeginTransactionAsync())
        {
            writer.Add(new Probe { Amount = 20.37m });
            Assert.Equal(1, await writer.SaveChangesAsync());
            await tx.CommitAsync();
        }

        await using var reader = new ProbeContext();
        Assert.Equal(20.37m, await reader.Set<Probe>().Select(p => p.Amount).SingleAsync());
    }

    /// <summary>将探测数据限定在单独表中，避免污染契约测试。</summary>
    private sealed class ProbeContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => TestDatabase.Configure(options);
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Probe>().Property(p => p.Amount).HasPrecision(18, 2);
    }

    /// <summary>用于验证不同数据库的十进制金额往返。</summary>
    private sealed class Probe
    {
        public int Id { get; set; }
        public decimal Amount { get; set; }
    }
}
