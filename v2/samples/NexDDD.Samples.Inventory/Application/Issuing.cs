using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Samples.Inventory.Domain;

namespace NexDDD.Samples.Inventory.Application;

/// <summary>申请从当前库存领用水表，成功时返回剩余数量。</summary>
/// <param name="Quantity">本次领用数量，单位为只，输入验证会拦截非正数。</param>
internal sealed record IssueStock([property: Range(1, int.MaxValue)] int Quantity) : ICommand<int>;

/// <summary>协调一次领用，将数量规则交给聚合，把产生的事件交给当前作用域的队列。</summary>
/// <param name="stock">本次演示中唯一的库存聚合。</param>
/// <param name="events">由分发器在最外层命令结束时处理的本地事件队列。</param>
internal sealed class IssueHandler(Stock stock, DomainEventQueue events) : ICommandHandler<IssueStock, int>
{
    /// <summary>通过输入验证后扣减库存，余量不足时向调用者传递领域异常。</summary>
    /// <param name="command">包含本次领用数量的命令。</param>
    /// <param name="ct">调用方的取消信号，在修改内存前检查。</param>
    /// <returns>本次扣减后可继续领用的数量。</returns>
    public Task<int> HandleAsync(IssueStock command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        stock.Issue(command.Quantity);
        // 内存示例没有持久化上下文，需要显式告诉队列从哪个聚合收集事件。
        events.Track(stock);
        return Task.FromResult(stock.Available);
    }
}

/// <summary>订阅已成功领用的事实，逐笔登记到当前作用域的内存台账。</summary>
/// <param name="journal">与查询处理器共享的领用记录，作用域结束后丢弃。</param>
internal sealed class RecordIssue(List<StockIssued> journal) : IDomainEventHandler<StockIssued>
{
    /// <summary>收到领用事件后追加一条记录，取消时停止登记。</summary>
    /// <param name="item">聚合已确认的库存标识和实际领用量。</param>
    /// <param name="ct">登记前检查的取消信号，内存示例无法回滚已发生的扣减。</param>
    /// <returns>登记完成的任务。</returns>
    public Task HandleAsync(StockIssued item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        journal.Add(item);
        return Task.CompletedTask;
    }
}
