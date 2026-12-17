using Microsoft.EntityFrameworkCore;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;
using Npgsql;

/// <summary>每次写入持有一个工作单元，唯一索引异常在应用的数据库边界处理。</summary>
sealed class Registry(IRepository<Meter, Guid> meters, IUnitOfWorkManager units)
{
    public async Task<Guid> Create(string number, string merchant, string name, DateTimeOffset at, CancellationToken ct = default)
    {
        var meter = new Meter(Guid.NewGuid(), number, merchant, name, at);
        await using var unit = await units.BeginAsync(ct);
        await meters.AddAsync(meter, ct);
        try { await unit.CompleteAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: "23505", ConstraintName: "meter_number" }) { throw new Duplicate(); }
        return meter.Id;
    }

    public async Task<bool> Change(Guid id, long version, string? name, CancellationToken ct = default)
    {
        await using var unit = await units.BeginAsync(ct);
        var meter = await meters.FindAsync(id, ct) ?? throw new Missing();
        if (meter.Version != version) throw new Conflict();
        if (name == null) meter.Disable(); else meter.Rename(name);
        meters.Update(meter, version);
        try { await unit.CompleteAsync(ct); }
        catch (ConcurrencyConflictException) { throw new Conflict(); }
        return true;
    }
}
