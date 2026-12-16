using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.UnitOfWork;
using System.Linq.Expressions;

namespace NexDDD.Database.Tests;

/// <summary>从三种驱动真正执行的 SQL 复核受限对账列表、汇总及导出。</summary>
public sealed partial class TradingTests
{
    [DatabaseFact]
    public async Task StatementUsesOneProjectionAndRespectsPeriodPartitionAndReadRule()
    {
        var sql = new List<string>();
        var services = new ServiceCollection();
        var access = new Visible();
        services.AddSingleton<IDataRule<Ledger>>(access);
        services.AddTrading(options =>
        {
            TestDatabase.Configure(options);
            options.LogTo(sql.Add, [RelationalEventId.CommandExecuted]);
        });
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var start = new DateTimeOffset(2030, 3, 1, 8, 0, 0, TimeSpan.FromHours(8));
        var filter = new StatementFilter(start, start.AddHours(1), 101, "counter");
        Ledger Row(int min, string merchant = "visible", string partition = "single", long account = 101,
            string channel = "counter") => new(Guid.NewGuid(), partition, channel, merchant, $"row{min}", account,
                min + 10, min == 5, 100, start.AddMinutes(min).ToUniversalTime());
        await using (var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
        {
            await sp.GetRequiredService<IRepository<Ledger, Guid>>().AddRangeAsync([
                Row(-1), Row(0), Row(5), Row(60), Row(1, "hidden"), Row(2, partition: "other"),
                Row(3, account: 102), Row(4, channel: "online")]);
            await unit.CompleteAsync();
        }
        Assert.Equal(1, access.WriteSelections);
        var report = sp.GetRequiredService<PaymentReport>();
        var query = report.Rows(filter, "amount");
        sql.Clear();
        var page = await query.ToPageAsync(1, 2);
        Assert.Equal(2, page.Total);
        Assert.Equal(["row5", "row0"], page.Items.Select(x => x.PaymentNo));
        Assert.Equal(2, sql.Count);
        const string aggregate = @"(?i)\bCOUNT(?:_BIG)?\s*\(";
        Assert.Matches(aggregate, sql[0]);
        sql.Clear();
        var slice = await query.ToSliceAsync(1, 1);
        Assert.True(slice.HasMore);
        Assert.Equal(-15, Assert.Single(slice.Items).Net);
        var statement = Assert.Single(sql);
        Assert.DoesNotMatch(aggregate, statement);
        Assert.Contains("ORDER BY", statement, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Balance", statement);
        foreach (var column in new[] { "Scope", "Merchant", "AccountId", "Channel", "OccurredAt" })
            Assert.Contains(column, statement.Split("WHERE").Last());
        sql.Clear();
        var export = new List<StatementRow>();
        await foreach (var row in query.AsAsyncEnumerable()) export.Add(row);
        Assert.Equal(page.Items, export);
        Assert.Single(sql);
        Assert.Equal(-5, await report.Filter(filter).SumAsync(x => x.Debit ? -x.Amount : x.Amount));
        Assert.Contains("SUM(", sql.Last(), StringComparison.OrdinalIgnoreCase);
        Assert.True(await report.Filter(filter).AnyAsync());
        Assert.Contains("EXISTS", sql.Last(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, await report.Filter(filter with { Account = null, Channel = null }).CountAsync());
        Assert.Empty(sp.GetRequiredService<TradingContext>().ChangeTracker.Entries());
        Assert.Throws<ArgumentException>(() => report.Rows(filter, "unknown"));
    }

    /// <summary>限制读取范围，验证统计和导出不能越过商户权限。</summary>
    private sealed class Visible : IDataRule<Ledger>
    {
        public Expression<Func<Ledger, bool>> Read => row => row.Merchant != "hidden";
        public int WriteSelections { get; private set; }
        public Expression<Func<Ledger, bool>> Write
        {
            get
            {
                WriteSelections++;
                return _ => true;
            }
        }
    }
}
