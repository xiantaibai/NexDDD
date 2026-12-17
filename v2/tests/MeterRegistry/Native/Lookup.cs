using Microsoft.EntityFrameworkCore;

/// <summary>复用商户授权后的筛选和投影，在 PostgreSQL 端完成分页、分段及汇总。</summary>
sealed class Lookup(MeterDb db)
{
    public async Task<Detail?> Find(Guid id, CancellationToken ct = default)
    {
        var m = await db.Set<Meter>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return m == null ? null : new Detail(m.Number, m.Name, m.Merchant, m.Active, m.Version);
    }

    private IQueryable<Meter> Filtered(Filter f)
    {
        if (f.From >= f.Until) throw new ArgumentOutOfRangeException(nameof(f.Until));
        var from = f.From.ToUniversalTime();
        var until = f.Until.ToUniversalTime();
        var query = db.Set<Meter>().AsNoTracking().Where(x => x.Installed >= from && x.Installed < until);
        if (f.Number != null) query = query.Where(x => x.Number == f.Number);
        if (f.Merchant != null) query = query.Where(x => x.Merchant == f.Merchant);
        if (f.Active != null) query = query.Where(x => x.Active == f.Active);
        if (f.NamePrefix != null) query = query.Where(x => x.Name.StartsWith(f.NamePrefix));
        return query;
    }

    private IQueryable<Row> Rows(Filter f, string sort)
    {
        var query = Filtered(f);
        var ordered = sort switch
        {
            "time" => query.OrderBy(x => x.Installed),
            "state" => query.OrderBy(x => x.Active),
            _ => throw new ArgumentException("排序字段不在允许范围内")
        };
        return ordered.ThenBy(x => x.Number).Select(x => new Row(x.Number, x.Name, x.Merchant, x.Active, x.Installed));
    }

    private static int Offset(int page, int size)
    {
        if (page < 1 || size is < 1 or > 500) throw new ArgumentOutOfRangeException();
        return checked((page - 1) * size);
    }

    public async Task<(List<Row> Items, long Total)> Page(Filter f, string sort, int page, int size, CancellationToken ct = default)
    {
        var offset = Offset(page, size);
        var query = Rows(f, sort);
        var count = await query.LongCountAsync(ct);
        return (await query.Skip(offset).Take(size).ToListAsync(ct), count);
    }

    public async Task<(List<Row> Items, bool HasMore)> Slice(Filter f, string sort, int page, int size, CancellationToken ct = default)
    {
        var rows = await Rows(f, sort).Skip(Offset(page, size)).Take(size + 1).ToListAsync(ct);
        var more = rows.Count > size;
        if (more) rows.RemoveAt(size);
        return (rows, more);
    }

    public IAsyncEnumerable<Row> Export(Filter f, string sort) => Rows(f, sort).AsAsyncEnumerable();

    public Task<Dictionary<bool, int>> Summary(Filter f, CancellationToken ct = default) =>
        Filtered(f).GroupBy(x => x.Active).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
}
