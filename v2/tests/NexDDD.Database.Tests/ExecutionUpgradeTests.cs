using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.UnitOfWork;
using Xunit.Abstractions;

namespace NexDDD.Database.Tests;

/// <summary>在独立数据库保留填有真实旧值的原表，暂停全部写入后切换并检验回退边界。</summary>
public sealed class ExecutionUpgradeTests(ITestOutputHelper output)
{
    private static void Configure(DbContextOptionsBuilder options) =>
        TestDatabase.ConfigureConnection(options, TestDatabase.Connection("nexddd_upgrade"));

    /// <summary>复现 M5 的 DateTimeOffset 默认映射，不借用新版 UTC 转换和精度声明。</summary>
    private sealed class Legacy : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => Configure(options);
        protected override void OnModelCreating(ModelBuilder model)
        {
            TradingContext.ConfigureBusinessTables(model);
            var entity = model.Entity<ExecutionRecord>();
            entity.ToTable("NexExecutions");
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(64);
            entity.Property(x => x.Owner).HasMaxLength(32);
            entity.Property(x => x.Fingerprint).HasMaxLength(128);
            entity.HasIndex(x => x.Until);
        }
    }

    /// <summary>只创建新映射的暂存表，切换前通过独立读取逐行复核。</summary>
    private sealed class Shadow : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => Configure(options);
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureDatabaseIdempotency();
            model.Entity<ExecutionRecord>().ToTable("NexNext");
        }
    }

    private static Task<ExecutionRecord[]> Read(DbContext db) =>
        db.Set<ExecutionRecord>().AsNoTracking().OrderBy(x => x.Key).ToArrayAsync();

    private static ExecutionRecord ConvertLegacy(ExecutionRecord row, bool instantKnown)
    {
        if (!instantKnown) throw new InvalidOperationException("旧值时区未核实，停止迁移。");
        return row with { Until = new DateTimeOffset(row.Until.UtcTicks / 10 * 10, TimeSpan.Zero) };
    }

    [DatabaseFact]
    public async Task UpgradeAndRollbackPopulatedExecutions()
    {
        await using var old = new Legacy();
        await TestDatabase.CreateSchemaAsync(old);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var command = new PostPayment(77, "P", "M", "original", 100);
        var rule = new PaymentPolicy().Describe(command);
        old.Add(new Account(77, 300));
        old.Add(new Ledger(Guid.NewGuid(), "single", "P", "M", "original", 77, 100, false, 300, now));
        var offset = now.AddHours(1).AddTicks(9999999).ToOffset(TimeSpan.FromHours(8));
        var rows = new ExecutionRecord[]
        {
            new("active", "one", null, now.AddHours(1), false),
            new("expired", "two", "pending", now.AddMinutes(-2), false),
            new("manual", "three", "verified", now.AddMinutes(-3), false),
            new("done", "four", "stored", now.AddDays(1).AddTicks(1), true),
            new(rule.Key("single"), "five", rule.Fingerprint, now.AddDays(-1), true),
            new("fraction", "seven", null, now.AddHours(1).AddTicks(1234567), true),
            new("offset", "six", "boundary", offset, true)
        };
        if (TestDatabase.Engine == "postgres")
        {
            // Npgsql 只接受零偏移量。先确认拒写，再按已知来源转换为相同时刻存入。
            await using var probe = new Legacy();
            probe.Add(rows[^1]);
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => probe.SaveChangesAsync());
            Assert.IsType<ArgumentException>(error.GetBaseException());
            rows[^1] = rows[^1] with { Until = offset.ToUniversalTime() };
        }
        old.AddRange(rows);
        await old.SaveChangesAsync();
        old.ChangeTracker.Clear();
        var baseline = await Read(old);
        Assert.Equal(rows.Length, baseline.Length);
        var column = old.Model.FindEntityType(typeof(ExecutionRecord))!.FindProperty("Until")!.GetColumnType();
        var actual = baseline.Single(x => x.Key == "offset").Until;
        output.WriteLine($"M7 {TestDatabase.Engine} {column} input={offset:O} stored={actual:O} ticks={actual.UtcTicks-offset.UtcTicks}");
        var fraction = baseline.Single(x => x.Key == "fraction").Until;
        output.WriteLine($"M7 fraction old={fraction:O} new={ConvertLegacy(baseline.Single(x => x.Key == "fraction"), true).Until:O}");
        foreach (var source in rows)
        {
            var persisted = baseline.Single(x => x.Key == source.Key);
            Assert.Equal(source with { Until = persisted.Until }, persisted);
            Assert.InRange(Math.Abs(source.Until.UtcTicks - persisted.Until.UtcTicks), 0, TimeSpan.TicksPerSecond);
        }
        Assert.Throws<InvalidOperationException>(() => ConvertLegacy(baseline[0], false));

        await using var shadow = new Shadow();
        await TestDatabase.CreateSchemaAsync(shadow);
        var target = baseline.Select(x => ConvertLegacy(x, true)).ToArray();
        shadow.AddRange(target);
        await shadow.SaveChangesAsync();
        Assert.Equal(target, await Read(shadow));
        await using var host = new ServiceCollection().AddTrading(Configure).Services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var current = sp.GetRequiredService<TradingContext>();
        await Switch(old, true);
        var migrated = await Read(current);
        Assert.Equal(target, migrated);
        Assert.All(migrated, row => Assert.Equal(TimeSpan.Zero, row.Until.Offset));
        // 切换后、放行写入前模拟验收失败。只允许在封写窗口且目标快照仍一致时换回。
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            try { throw new IOException("切换后注入故障"); }
            catch
            {
                await Rollback(current, target);
                throw;
            }
        });
        var restored = await Read(old);
        Assert.Equal(baseline, restored);
        Assert.Equal(actual.Offset, restored.Single(x => x.Key == "offset").Until.Offset);
        var marker = rows[0] with { Key = "legacy-check" };
        old.Add(marker);
        await old.SaveChangesAsync();
        Assert.Contains(marker, await Read(old));
        old.Remove(marker);
        await old.SaveChangesAsync();
        Assert.Equal(baseline, await Read(old));
        await Switch(old, true);
        await VerifyBusiness(sp, now, command, target);
        var latest = await Read(current);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Rollback(current, target));
        Assert.Equal(latest, await Read(current));
    }

    private static async Task VerifyBusiness(IServiceProvider sp, DateTimeOffset now, PostPayment command, ExecutionRecord[] target)
    {
        var store = sp.GetProvider<IIdempotencyStore>();
        var previous = target.Single(x => x.Key == "expired");
        var next = previous with { Owner = "replacement", Until = now.AddMinutes(5) };
        Assert.Equal(ClaimStatus.Uncertain, await store.ClaimAsync(next, false, default));
        Assert.Equal(ClaimStatus.Acquired, await store.ClaimAsync(next, true, default));
        await using (var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync())
        {
            var lost = await Assert.ThrowsAsync<IdempotencyException>(() => store.CompleteAsync(previous, next.Until, default));
            Assert.Equal(ClaimStatus.LostOwnership, lost.Status);
            await Assert.ThrowsAsync<RollbackOnlyException>(() => unit.CompleteAsync());
        }
        Assert.Equal(next, await store.InspectAsync(previous.Key, default));
        var recovery = Assert.IsAssignableFrom<IIdempotencyRecovery>(store);
        var pending = target.Single(x => x.Key == "manual");
        Assert.True(await recovery.ResolveAsync(pending, VerifiedOutcome.Applied, TimeSpan.FromDays(1)));
        Assert.True((await store.InspectAsync(pending.Key, default))!.Completed);
        Assert.Equal(1, await sp.GetRequiredService<IDatabaseIdempotencyCleanup>().DeleteExpiredAsync());
        Assert.Null(await store.InspectAsync(new PaymentPolicy().Describe(command).Key("single"), default));
        Assert.Equal(new Receipt("original", 300), await sp.GetRequiredService<ICommandDispatcher>().SendAsync(command));
        var db = sp.GetRequiredService<TradingContext>();
        Assert.Equal(300, (await db.Set<Account>().SingleAsync()).Balance);
        Assert.Equal(1, await db.Set<Ledger>().CountAsync());
        Assert.Equal(target.Single(x => x.Key == "active"), await store.InspectAsync("active", default));
    }

    private static async Task Rollback(DbContext current, ExecutionRecord[] expected)
    {
        var actual = await Read(current);
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException("新表已有变化，禁止以旧表覆盖。");
        await Switch(current, false);
    }

    private static Task Switch(DbContext db, bool forward)
    {
        var sql = TestDatabase.Engine switch
        {
            "postgres" => forward
                ? """ALTER TABLE "NexExecutions" RENAME TO "NexOld"; ALTER TABLE "NexNext" RENAME TO "NexExecutions";"""
                : """ALTER TABLE "NexExecutions" RENAME TO "NexNext"; ALTER TABLE "NexOld" RENAME TO "NexExecutions";""",
            "sqlserver" => forward
                ? "SET XACT_ABORT ON; BEGIN TRAN; EXEC sp_rename 'NexExecutions', 'NexOld'; EXEC sp_rename 'NexNext', 'NexExecutions'; COMMIT;"
                : "SET XACT_ABORT ON; BEGIN TRAN; EXEC sp_rename 'NexExecutions', 'NexNext'; EXEC sp_rename 'NexOld', 'NexExecutions'; COMMIT;",
            "mysql" => forward
                ? "RENAME TABLE NexExecutions TO NexOld, NexNext TO NexExecutions"
                : "RENAME TABLE NexExecutions TO NexNext, NexOld TO NexExecutions",
            _ => throw new NotSupportedException()
        };
        return db.Database.ExecuteSqlRawAsync(sql);
    }
}
