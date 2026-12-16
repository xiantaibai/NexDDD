using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>以独立短事务占位，并在业务事务内核对执行者后登记完成。</summary>
[StoreTransaction(true)]
internal sealed class DatabaseIdempotency(EfSession session, IServiceScopeFactory scopes, TimeProvider clock,
    IUnitOfWorkManager manager)
    : IIdempotencyStore, IIdempotencyRecovery
{
    public bool Transactional => true;

    public async Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        var records = db.Set<ExecutionRecord>();
        var current = await records.AsNoTracking().SingleOrDefaultAsync(x => x.Key == claim.Key, ct);
        if (current is null)
        {
            db.Add(claim);
            try
            {
                await db.SaveChangesAsync(ct);
                return ClaimStatus.Acquired;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                current = await records.AsNoTracking().SingleOrDefaultAsync(x => x.Key == claim.Key, ct);
                if (current is null)
                    throw;
            }
        }
        var expired = current.Until <= clock.GetUtcNow();
        if ((!current.Completed || !expired) && current.Fingerprint != claim.Fingerprint)
            return ClaimStatus.Conflict;
        if (!expired)
            return current.Completed ? ClaimStatus.Completed : ClaimStatus.Processing;
        if (!current.Completed && !allowTakeover)
            return ClaimStatus.Uncertain;

        var changed = await records.Where(x => x.Key == claim.Key && x.Owner == current.Owner &&
                x.Completed == current.Completed && x.Until == current.Until)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Owner, claim.Owner)
                .SetProperty(x => x.Fingerprint, claim.Fingerprint)
                .SetProperty(x => x.Until, claim.Until)
                .SetProperty(x => x.Completed, false), ct);
        return changed == 1 ? ClaimStatus.Acquired : ClaimStatus.Processing;
    }

    public async Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EfSession>().Context.Set<ExecutionRecord>()
            .AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
    }

    public async Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct)
    {
        var db = session.Context;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("完成幂等标记必须加入当前业务事务。");
        var count = await Owned(db, claim).ExecuteUpdateAsync(set => set.SetProperty(x => x.Completed, true)
            .SetProperty(x => x.Until, until), ct);
        if (count != 1)
        {
            var lost = new IdempotencyException(ClaimStatus.LostOwnership);
            manager.Current?.MarkRollbackOnly(lost);
            throw lost;
        }
    }

    public async Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        await Owned(db, claim).ExecuteDeleteAsync(ct);
    }

    public async Task<bool> ResolveAsync(ExecutionRecord observed, VerifiedOutcome outcome, TimeSpan retention, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (observed.Completed || observed.Until > now) return false;
        if (!Enum.IsDefined(outcome) || retention <= TimeSpan.Zero)
            throw new ArgumentException("必须明确核实结果并指定正值保留期。");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        var snapshot = Owned(db, observed).Where(x => x.Until == observed.Until && x.Fingerprint == observed.Fingerprint);
        if (outcome == VerifiedOutcome.NoEffect)
            return await snapshot.ExecuteDeleteAsync(ct) == 1;
        var until = now + retention;
        return await snapshot.ExecuteUpdateAsync(set => set.SetProperty(x => x.Completed, true)
            .SetProperty(x => x.Until, until), ct) == 1;
    }

    private static IQueryable<ExecutionRecord> Owned(DbContext db, ExecutionRecord claim) =>
        db.Set<ExecutionRecord>().Where(x => x.Key == claim.Key && x.Owner == claim.Owner && !x.Completed);
}

/// <summary>在指定业务上下文中显式启用数据库幂等记录和事务支持。</summary>
public static class DatabaseIdempotencyExtensions
{
    public static INexDddBuilder AddDatabaseIdempotency(this INexDddBuilder builder, string? name = null)
    {
        builder.Services.TryAddScoped<IDatabaseIdempotencyCleanup, DatabaseIdempotencyCleanup>();
        return builder.AddIdempotency().RequireProvider<IUnitOfWorkManager>()
            .AddProvider<IIdempotencyStore, DatabaseIdempotency>(name);
    }

    public static ModelBuilder ConfigureDatabaseIdempotency(this ModelBuilder model)
    {
        var entity = model.Entity<ExecutionRecord>();
        entity.ToTable("NexExecutions");
        entity.HasKey(x => x.Key);
        entity.Property(x => x.Key).HasMaxLength(64);
        entity.Property(x => x.Owner).HasMaxLength(32);
        entity.Property(x => x.Fingerprint).HasMaxLength(128);
        entity.Property(x => x.Until).HasConversion(
            instant => instant.UtcDateTime,
            stored => new DateTimeOffset(DateTime.SpecifyKind(stored, DateTimeKind.Utc))).HasPrecision(6);
        entity.HasIndex(x => x.Until);
        return model;
    }
}
