using NexDDD.Idempotency;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Domain;

namespace NexDDD.Samples.Trading.Application;

/// <summary>以左闭右开的结算时间和可选账户、渠道限定对账范围。</summary>
public sealed record StatementFilter(DateTimeOffset From, DateTimeOffset Until, long? Account = null, string? Channel = null);

/// <summary>仅向对账列表和导出文件公开支付号、发生时间和带方向的金额。</summary>
public sealed record StatementRow(string PaymentNo, DateTimeOffset OccurredAt, decimal Net);

/// <summary>从权限过滤后的流水构建列表、统计及流式导出查询，稳定排序后再执行投影。</summary>
public sealed class PaymentReport(ILinqQuery<Ledger> entries, IOperationScope? scope = null)
{
    private static readonly Dictionary<string, Func<IQueryable<Ledger>, IOrderedQueryable<Ledger>>> Orders = new()
    {
        ["time"] = rows => rows.OrderBy(x => x.OccurredAt),
        ["amount"] = rows => rows.OrderByDescending(x => x.Amount)
    };

    public IQueryable<Ledger> Filter(StatementFilter criteria)
    {
        var partition = scope?.Key ?? "single";
        return entries.Query().Where(x => x.Scope == partition)
            .WhereInPeriod(x => x.OccurredAt, criteria.From, criteria.Until)
            .WhereIf(criteria.Account.HasValue, x => x.AccountId == criteria.Account)
            .WhereIf(criteria.Channel != null, x => x.Channel == criteria.Channel);
    }

    public IQueryable<StatementRow> Rows(StatementFilter criteria, string sort = "time") =>
        Filter(criteria).OrderByAllowed(sort, Orders, x => x.Id)
            .Select(x => new StatementRow(x.PaymentNo, x.OccurredAt, x.Debit ? -x.Amount : x.Amount));
}
