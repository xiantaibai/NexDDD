using Microsoft.EntityFrameworkCore;
using Npgsql;

/// <summary>档案写入用一个显式事务，约束冲突只翻译本模块已知的唯一索引。</summary>
sealed class Registry(MeterDb db)
{
    public async Task<Guid> Create(string number, string merchant, string name, DateTimeOffset at, CancellationToken ct = default)
    {
        var meter = new Meter(Guid.NewGuid(), number, merchant, name, at);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Add(meter);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: "23505", ConstraintName: "meter_number" }) { throw new Duplicate(); }
        await tx.CommitAsync(ct);
        return meter.Id;
    }

    public async Task<bool> Change(Guid id, long version, string? name, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var meter = await db.Set<Meter>().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new Missing();
        if (meter.Version != version) throw new Conflict();
        if (name == null) meter.Disable(); else meter.Rename(name);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new Conflict(); }
        await tx.CommitAsync(ct);
        return true;
    }
}
