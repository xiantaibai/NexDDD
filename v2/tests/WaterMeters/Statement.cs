using NexDDD.Repositories;

/// <summary>只导出授权范围内对账必需的三个字段。</summary>
sealed record Line(string Payment, long Account, decimal Amount);

/// <summary>在权限已生效的查询上复用时间和金额条件，支付号在当前租户内唯一。</summary>
sealed class Statement(ILinqQuery<Posting> entries)
{
    private static readonly Dictionary<string, Func<IQueryable<Posting>, IOrderedQueryable<Posting>>> Sort = new()
    {
        ["time"] = rows => rows.OrderBy(x => x.At),
        ["amount"] = rows => rows.OrderByDescending(x => x.Amount)
    };
    public IQueryable<Posting> Filter(DateTimeOffset from, DateTimeOffset until, decimal minimum) =>
        entries.Query().WhereInPeriod(x => x.At, from, until).Where(x => x.Amount >= minimum);
    public IQueryable<Line> Rows(IQueryable<Posting> rows, string field) =>
        rows.OrderByAllowed(field, Sort, x => x.Payment).Select(x => new Line(x.Payment, x.Account, x.Amount));
}
