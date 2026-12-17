using System.Collections.Concurrent;
using NexDDD.Domain;
using NexDDD.Locking;
using NexDDD.Provider.Cap;
using NexDDD.UnitOfWork;
using DotNetCore.CAP;

/// <summary>冻结入账时的账户、金额和回执余额。</summary>
[EventContract("water.credited", 1)]
sealed record Credited(string Payment, long Account, decimal Amount, decimal Balance) : IIntegrationEvent;

/// <summary>设备组和报表组分别持久化处理结果，业务号与传输号分离。</summary>
sealed class Projection(Guid id, string kind, string payment, long account, decimal amount, decimal balance, Guid message)
    : AggregateRoot<Guid>(id), IHasTenant
{
    public long? TenantId { get; private set; }
    public string Kind { get; private set; } = kind;
    public string Payment { get; private set; } = payment;
    public long Account { get; private set; } = account;
    public decimal Amount { get; private set; } = amount;
    public decimal Balance { get; private set; } = balance;
    public Guid Message { get; private set; } = message;
}

/// <summary>按租户和支付号等待两组实际提交，计时器不参与业务去重或故障恢复。</summary>
static class Delivery
{
    private static readonly ConcurrentDictionary<(long, string, string), TaskCompletionSource<long>> Pending = new();
    private static TaskCompletionSource<long> Signal(long tenant, string payment, string kind) =>
        Pending.GetOrAdd((tenant, payment, kind), _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    internal static Task<long> Wait(long tenant, string payment, string kind) =>
        Signal(tenant, payment, kind).Task.WaitAsync(TimeSpan.FromSeconds(60));
    internal static void Clear() => Pending.Clear();

    internal static async Task Write(IServiceProvider sp, string kind, Credited c, IntegrationEnvelope envelope, CancellationToken ct)
    {
        var tenant = sp.GetRequiredService<ICurrentTenant>().RequireId();
        Check(tenant == envelope.TenantId && c.Payment == envelope.CorrelationId, "通知租户及业务号");
        var rows = sp.GetRequiredService<IRepository<Projection, Guid>>();
        var past = await rows.SingleOrDefaultAsync(x => x.Payment == c.Payment && x.Kind == kind, ct);
        if (past == null)
            await rows.AddAsync(new Projection(Guid.CreateVersion7(), kind, c.Payment, c.Account,
                c.Amount, c.Balance, envelope.MessageId), ct);
        else
            Check(past.Account == c.Account && past.Amount == c.Amount && past.Balance == c.Balance, "投递参数冲突");
        sp.GetRequiredService<IUnitOfWorkManager>().Current!.OnFinished(result =>
        {
            if (result == TransactionOutcome.Committed)
                Signal(tenant, c.Payment, kind).TrySetResult(Stopwatch.GetTimestamp());
            return ValueTask.CompletedTask;
        });
    }
}

/// <summary>消费内命令登记待执行指令，不操作实际设备。</summary>
sealed record Issue(Credited Item, IntegrationEnvelope Message) : ICommand<bool>;

/// <summary>对同笔通知的设备登记使用 Redis 命令锁，不用于充值写入。</summary>
sealed class DeviceKey : ICommandLockPolicy<Issue>
{
    public LockRule Describe(Issue c) => new("water.device", c.Item.Payment, TimeSpan.FromSeconds(15));
}

/// <summary>在设备组消费事务内写入业务唯一的待处理指令。</summary>
sealed class SaveInstruction(IServiceProvider sp) : ICommandHandler<Issue, bool>
{
    public async Task<bool> HandleAsync(Issue c, CancellationToken ct)
    {
        await Delivery.Write(sp, "device", c.Item, c.Message, ct);
        return true;
    }
}

/// <summary>将设备消费委托给受保护的内层命令。</summary>
sealed class Device(ICommandDispatcher dispatcher) : IIntegrationHandler<Credited>
{
    public Task HandleAsync(Credited item, IntegrationEnvelope message, CancellationToken ct) =>
        dispatcher.SendAsync(new Issue(item, message), ct);
}

/// <summary>单独提交可供对账的报表事实。</summary>
sealed class Report(IServiceProvider sp) : IIntegrationHandler<Credited>
{
    public Task HandleAsync(Credited item, IntegrationEnvelope message, CancellationToken ct) =>
        Delivery.Write(sp, "report", item, message, ct);
}

/// <summary>仅分发信封，消费组先验证上下文，再建立数据作用域。</summary>
sealed class Routes(IIntegrationConsumer consumer) : ICapSubscribe
{
    [CapSubscribe("water.credited.v1", Group = "device")]
    public Task Device(IntegrationEnvelope message, CancellationToken ct) => consumer.ConsumeOrThrowAsync("device", message, ct);
    [CapSubscribe("water.credited.v1", Group = "report")]
    public Task Report(IntegrationEnvelope message, CancellationToken ct) => consumer.ConsumeOrThrowAsync("report", message, ct);
}
