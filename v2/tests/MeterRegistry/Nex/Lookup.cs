using Microsoft.EntityFrameworkCore;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;

/// <summary>在受限只读查询上组合筛选、排序白名单、分页和原生 EF 分组。</summary>
sealed class Lookup(IReadRepository<Meter, Guid> read, ILinqQuery<Meter> meters)
{
    public async Task<Detail?> Find(Guid id, CancellationToken ct = default)
    {
        var m = await read.FindAsync(id, ct);
        return m == null ? null : new Detail(m.Number, m.Name, m.Merchant, m.Active, m.Version);
    }

    private IQueryable<Meter> Filtered(Filter f) =>
        meters.Query().WhereInPeriod(x => x.Installed, f.From, f.Until)
            .WhereIf(f.Number != null, x => x.Number == f.Number)
            .WhereIf(f.Merchant != null, x => x.Merchant == f.Merchant)
            .WhereIf(f.NamePrefix != null, x => x.Name.StartsWith(f.NamePrefix!))
            .WhereIf(f.Active != null, x => x.Active == f.Active);

    private static readonly Dictionary<string, Func<IQueryable<Meter>, IOrderedQueryable<Meter>>> Sort = new()
    {
        ["time"] = q => q.OrderBy(x => x.Installed),
        ["state"] = q => q.OrderBy(x => x.Active)
    };

    private IQueryable<Row> Rows(Filter f, string sort) =>
        Filtered(f).OrderByAllowed(sort, Sort, x => x.Number)
            .Select(x => new Row(x.Number, x.Name, x.Merchant, x.Active, x.Installed));

    public Task<Page<Row>> Page(Filter f, string sort, int page, int size, CancellationToken ct = default) =>
        Rows(f, sort).ToPageAsync(page, size, ct);

    public Task<Slice<Row>> Slice(Filter f, string sort, int page, int size, CancellationToken ct = default) =>
        Rows(f, sort).ToSliceAsync(page, size, ct);

    public IAsyncEnumerable<Row> Export(Filter f, string sort) => Rows(f, sort).AsAsyncEnumerable();

    public Task<Dictionary<bool, int>> Summary(Filter f, CancellationToken ct = default) =>
        Filtered(f).GroupBy(x => x.Active).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
}
