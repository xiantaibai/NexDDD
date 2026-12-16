using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Identity;
using NexDDD.Provider.Snowflake;

// 只为一次性样例创建两个全新节点。实际宿主复用运维预置的持久卷。
var folder = Directory.CreateTempSubdirectory();
try
{
    var orders = new SnowflakeOptions { NodeId = 1, StateDirectory = folder.FullName };
    var ledger = new SnowflakeOptions { NodeId = 2, StateDirectory = folder.FullName };
    orders.ProvisionNewNode();
    ledger.ProvisionNewNode();
    using var host = new ServiceCollection().AddNexDDD().AddSnowflake(orders).AddSnowflake(ledger, "ledger")
        .Services.BuildServiceProvider(true);
    host.ValidateNexDDD();
    var order = new MeterOrder(await host.GetProvider<IIdGenerator<long>>().NextAsync());
    var entry = await host.GetProvider<IIdGenerator<long>>("ledger").NextAsync();
    if (order.Id == entry || await host.GetProvider<IIdGenerator<Guid>>().NextAsync() == Guid.Empty)
        throw new InvalidOperationException("标识分配错误。");
    Console.WriteLine($"充值订单 {order.Id}，入账明细 {entry}。");
}
finally { folder.Delete(true); }

/// <summary>应用层在创建水表充值订单前分配主键，支付幂等键由业务另行提供。</summary>
internal sealed record MeterOrder(long Id);
