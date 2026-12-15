using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using NexDDD.Idempotency;
using Xunit.Abstractions;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>不连接数据库即可发现 SQL Server 模型和翻译错误，数据库行为由隔离实测另行验证。</summary>
public sealed class SqlServerTranslationTests(ITestOutputHelper output)
{
    [Fact]
    public void TradingSchemaIncludesExternalIdsConcurrencyAndUniquePayment()
    {
        using var db = CreateContext();
        var ddl = db.Database.GenerateCreateScript();
        Assert.Contains("[Id] bigint NOT NULL", ddl);
        Assert.DoesNotContain("IDENTITY", ddl);
        Assert.Contains("[Balance] decimal(18,2)", ddl);
        Assert.Contains("[OccurredAt] datetimeoffset", ddl);
        Assert.Contains("CREATE UNIQUE INDEX", ddl);
        Assert.Contains("ON [Ledger] ([Scope], [Channel], [Merchant], [PaymentNo])", ddl);
        Assert.Contains("CREATE TABLE [NexExecutions]", ddl);
        Assert.Contains("CREATE TABLE [NexAudit]", ddl);
        Assert.True(db.Model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.Version))!.IsConcurrencyToken);
    }

    [Fact]
    public void StablePagingAndOwnerCheckTranslateWithoutOpeningAConnection()
    {
        using var db = CreateContext();
        var sql = db.Set<Ledger>().Where(row => row.Scope == "tenant/1")
            .OrderBy(row => row.Amount).ThenBy(row => row.Id).Skip(10).Take(11).ToQueryString();
        Assert.Contains("[Scope] =", sql);
        Assert.Matches(@"ORDER BY \[\w+\]\.\[Amount\], \[\w+\]\.\[Id\]", sql);
        Assert.Contains("OFFSET ", sql);
        Assert.Contains("ROWS FETCH NEXT ", sql);
        var owner = db.Set<ExecutionRecord>().Where(x => x.Key == "key" && x.Owner == "owner" && !x.Completed)
            .Select(x => x.Until).ToQueryString();
        foreach (var field in new[] { "Key", "Owner", "Completed" })
            Assert.Contains($"[{field}]", owner.Split("WHERE").Last());
    }

    [Fact]
    public async Task BatchVersionIncrementTranslatesBeforeSendingAnySql()
    {
        var options = new DbContextOptionsBuilder<TradingContext>().UseSqlServer()
            .AddInterceptors(new OfflineConnection(), new InspectWrite()).Options;
        await using var db = new TradingContext(options);
        long[] accounts = [1, 2];
        var command = await Assert.ThrowsAsync<GeneratedSql>(() => db.Set<Account>()
            .Where(row => accounts.Contains(row.Id) && row.Version == 3)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Version, row => row.Version + 1)));
        output.WriteLine(command.Text);
        Assert.Contains("UPDATE", command.Text);
        Assert.Contains("WHERE", command.Text);
        var where = command.Text.Split("WHERE").Last();
        Assert.Contains("[Id]", where);
        Assert.Contains("[Version]", where);
        Assert.True(VersionSql.IncrementsVersion(command.Text), command.Text);
        Assert.False(VersionSql.IncrementsVersion("SET Version = Version + 10 WHERE Id = 1"));
        Assert.False(VersionSql.IncrementsVersion("SET Version = Amount + 1 WHERE Id = 1"));
        Assert.False(VersionSql.IncrementsVersion("SET Amount = Version + CAST(1 AS bigint)"));
    }

    /// <summary>离线测试只构造命令，禁止驱动连接数据库。</summary>
    private sealed class OfflineConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken ct = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>在驱动收到执行请求前终止并传出生成的命令文本，不返回影响行数。</summary>
    private sealed class InspectWrite : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            throw new GeneratedSql(command.CommandText);
    }

    /// <summary>将尚未执行的语句交给离线翻译断言。</summary>
    private sealed class GeneratedSql(string text) : Exception
    {
        public string Text => text;
    }

    private static TradingContext CreateContext() =>
        new(new DbContextOptionsBuilder<TradingContext>().UseSqlServer().Options);
}
