using NexDDD.Dispatching;
using NexDDD.Samples.Inventory.Domain;

namespace NexDDD.Samples.Inventory.Application;

/// <summary>读取当前库存及其领用台账，供调用方核对扣减结果。</summary>
internal sealed record GetStock : IQuery<StockSummary>;

/// <summary>向调用方提供可用数量和累计领用量的只读快照，避免泄露可修改的聚合。</summary>
/// <param name="Available">当前可用水表数量，单位为只。</param>
/// <param name="Issued">按已登记事件汇总的领用数量，单位为只。</param>
internal sealed record StockSummary(int Available, int Issued);

/// <summary>将聚合余量与本地事件台账投影成一次查询结果，不触发库存变更。</summary>
/// <param name="stock">当前作用域内的水表库存。</param>
/// <param name="journal">订阅者在当前作用域内登记的领用记录。</param>
internal sealed class GetStockHandler(Stock stock, List<StockIssued> journal) : IQueryHandler<GetStock, StockSummary>
{
    /// <summary>按库存标识汇总领用量，首次领用前合计为零。</summary>
    /// <param name="query">读取当前库存的无参请求。</param>
    /// <param name="ct">调用方的取消信号，已取消时停止读取。</param>
    /// <returns>余量和已领用数量的快照。</returns>
    public Task<StockSummary> HandleAsync(GetStock query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var issued = journal.Where(item => item.StockId == stock.Id).Sum(item => item.Quantity);
        return Task.FromResult(new StockSummary(stock.Available, issued));
    }
}
