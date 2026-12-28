using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using Xunit.Abstractions;

namespace NexDDD.Database.Tests;

/// <summary>使用真实执行的命令检查筛选、聚合及分段的 SQL 行为。</summary>
public sealed class QueryTests(ITestOutputHelper output)
{
    /// <summary>分页参数在发出 SQL 前验证，即使只使用默认页大小也必须遵守服务端上限。</summary>
    [Fact]
    public async Task DefaultPageSizeHonorsServerLimit()
    {
        var rows = Array.Empty<int>().AsQueryable();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rows.ToPageAsync(maxPageSize: 19));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rows.ToSliceAsync(maxPageSize: 19));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rows.ToPageAsync(pageSize: 501));
        await Assert.ThrowsAsync<OverflowException>(() => rows.ToSliceAsync(pageNumber: int.MaxValue));
    }

    /// <summary>用同一筛选规则检查总数、无计数分段与稳定顺序，参数无效时应在查询前失败。</summary>
    [DatabaseFact]
    public async Task SharedFilterUsesStableOrderingServerSumAndNoCountForSlice()
    {
        var services = new ServiceCollection();
        var capture = new SqlCapture();
        services.AddNexDDD().AddEntityFrameworkCore<Report>(options =>
        {
            TestDatabase.Configure(options);
            options.AddInterceptors(capture);
        });
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Report>();
        await TestDatabase.CreateSchemaAsync(db);
        db.AddRange(new Entry(5, 20), new Entry(2, 20), new Entry(4, 20), new Entry(3, 10), new Entry(1, 30));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var filtered = scope.ServiceProvider.GetRequiredService<ILinqQuery<Entry>>().Query()
            .WhereIf(true, x => x.Id > 1).WhereAny(x => x.Amount == 20, y => y.Amount == 30)
            .WhereAll(x => x.Id > 0, x => x.Amount > 0);
        var orders = new Dictionary<string, Func<IQueryable<Entry>, IOrderedQueryable<Entry>>>
        {
            ["amount"] = query => query.OrderBy(row => row.Amount)
        };
        var rows = filtered.OrderByAllowed("amount", orders, x => x.Id).Select(x => new Row(x.Id));
        capture.Sql.Clear();
        var page = await rows.ToPageAsync(1, 2);
        Assert.Equal(3, page.Total);
        Assert.Equal([2L, 4L], page.Items.Select(x => x.Id));
        Assert.Equal(2, capture.Sql.Count);
        Assert.Contains("COUNT", capture.Sql.First(), StringComparison.OrdinalIgnoreCase);
        capture.Sql.Clear();
        var slice = await rows.ToSliceAsync(1, 2);
        Assert.True(slice.HasMore);
        Assert.Equal(page.Items, slice.Items);
        var sql = Assert.Single(capture.Sql);
        Assert.DoesNotContain("COUNT", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
        output.WriteLine(sql);
        var last = await rows.ToSliceAsync(2, 2);
        Assert.False(last.HasMore);
        Assert.Equal(5, Assert.Single(last.Items).Id);
        capture.Sql.Clear();
        var defaults = await rows.ToPageAsync();
        Assert.Equal(3, defaults.Total);
        Assert.Equal([2L, 4L, 5L], defaults.Items.Select(x => x.Id));
        Assert.Equal(2, capture.Sql.Count);
        capture.Sql.Clear();
        var first = await rows.ToSliceAsync();
        Assert.False(first.HasMore);
        Assert.Equal(defaults.Items, first.Items);
        Assert.DoesNotContain("COUNT", Assert.Single(capture.Sql), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(60, await filtered.SumAsync(row => row.Amount));
        Assert.Contains("SUM(", capture.Sql.Last(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Throws<ArgumentException>(() => filtered.OrderByAllowed("other", orders, x => x.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rows.ToPageAsync(0, 2));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rows.ToSliceAsync(1, 3, maxPageSize: 2));
        await Assert.ThrowsAsync<OverflowException>(() => rows.ToSliceAsync(int.MaxValue, 2));
    }

    /// <summary>只记录命令文本用于断言，忽略参数值。</summary>
    private sealed class SqlCapture : DbCommandInterceptor
    {
        /// <summary>实际提交给数据库的查询文本，按执行顺序记录。</summary>
        public List<string> Sql { get; } = [];
        /// <summary>在执行前记录 SQL 并原样返回拦截结果，避免改变查询行为。</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>承载读取端所需的最小字段。</summary>
    private sealed record Row(long Id);
    /// <summary>表示可以按金额排序的测试明细。</summary>
    private sealed record Entry(long Id, int Amount) : IEntity<long>;
    /// <summary>映射明细并保留独立的数据库探测表。</summary>
    private sealed class Report(DbContextOptions<Report> options) : DbContext(options)
    {
        /// <summary>配置报表实体及框架默认映射约定。</summary>
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Entry>();
            model.ConfigureNexDDD();
        }
    }
}
