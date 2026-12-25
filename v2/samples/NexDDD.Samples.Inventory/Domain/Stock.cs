using NexDDD.Domain;

namespace NexDDD.Samples.Inventory.Domain;

/// <summary>记录一次已经扣减的领用量，供本地台账登记，避免订阅者再次扣库存。</summary>
/// <param name="StockId">发生领用的库存标识。</param>
/// <param name="Quantity">本次实际领用的水表数量，单位为只。</param>
internal sealed record StockIssued(long StockId, int Quantity) : IDomainEvent;

/// <summary>维护一种水表的可用库存，只有满足数量与余量约束的领用才产生事件。</summary>
internal sealed class Stock : AggregateRoot
{
    /// <summary>用应用层分配的标识和非负期初数量建立库存。</summary>
    /// <param name="id">库存标识，由应用层在领用前确定。</param>
    /// <param name="available">期初可领用数量，单位为只，负数会导致初始化失败。</param>
    public Stock(long id, int available) : base(id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(available);
        Available = available;
    }

    /// <summary>当前还可领用的水表数量，单位为只。</summary>
    public int Available { get; private set; }

    /// <summary>在修改库存前检查领用数量，失败时保留原库存且不记录事件。</summary>
    /// <param name="quantity">本次领用的水表数量，单位为只，须在一只到当前余量之间。</param>
    /// <exception cref="DomainException">数量非正或余量不足，调用方可按错误码提示调整数量。</exception>
    public void Issue(int quantity)
    {
        if (quantity <= 0)
            throw new DomainException(new ErrorDefinition("Stock.InvalidQuantity", "领用数量必须为正数。"));
        if (quantity > Available)
            throw new DomainException(new ErrorDefinition("Stock.Insufficient", "可用库存不足。"));

        Available -= quantity;
        Raise(new StockIssued(Id, quantity));
    }
}
