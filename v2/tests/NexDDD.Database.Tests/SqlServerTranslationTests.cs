using Microsoft.EntityFrameworkCore;
using NexDDD.Idempotency;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>不连接数据库即可发现 SQL Server 模型和翻译错误，数据库行为由隔离实测另行验证。</summary>
public sealed class SqlServerTranslationTests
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

    private static TradingContext CreateContext() =>
        new(new DbContextOptionsBuilder<TradingContext>().UseSqlServer().Options);
}
