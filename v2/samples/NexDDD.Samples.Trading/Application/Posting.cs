using System.ComponentModel.DataAnnotations;
using System.Globalization;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Idempotency;
using NexDDD.Identity;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Domain;

namespace NexDDD.Samples.Trading.Application;

/// <summary>接收支付方重试时保持稳定的业务编号，人民币以元为单位。</summary>
public sealed record PostPayment(long AccountId, [property: Required, MaxLength(32)] string Channel,
    [property: Required, MaxLength(32)] string Merchant, [property: Required, MaxLength(64)] string PaymentNo,
    decimal Amount, bool Debit = false) : ICommand<Receipt>;

/// <summary>返回该笔交易记录的余额，重复请求不会看到之后的交易变化。</summary>
public sealed record Receipt(string PaymentNo, decimal Balance);

/// <summary>从稳定的交易号和规范化的金额、账户、方向提取幂等依据。</summary>
public sealed class PaymentPolicy : IIdempotencyPolicy<PostPayment>
{
    public IdempotencyRule Describe(PostPayment command) => new("account.post.v1",
        IdempotencyRule.Digest(command.Channel, command.Merchant, command.PaymentNo),
        IdempotencyRule.Digest(command.AccountId.ToString(CultureInfo.InvariantCulture), "CNY",
            command.Amount.ToString("G29", CultureInfo.InvariantCulture), command.Debit ? "debit" : "credit"));
}

/// <summary>通过受限聚合仓储执行资金变更，避免持久层替代业务校验。</summary>
public sealed class PostingHandler(IRepository<Account, long> accounts, TimeProvider clock, IOperationScope? scope = null)
    : ICommandHandler<PostPayment, Receipt>
{
    private readonly IReadRepository<Ledger, Guid>? _ledger;

    public PostingHandler(IRepository<Account, long> accounts, TimeProvider clock,
        IReadRepository<Ledger, Guid> ledger, IOperationScope? scope = null) : this(accounts, clock, scope)
        => _ledger = ledger;

    public async Task<Receipt> HandleAsync(PostPayment command, CancellationToken ct)
    {
        if (_ledger != null && await ReadReceipt.FindAsync(_ledger, scope, command, ct) is { } original)
            return original;
        var account = await accounts.GetAsync(command.AccountId, ct);
        account.Post(scope?.Key ?? "single", command.Channel, command.Merchant, command.PaymentNo, command.Amount,
            command.Debit, clock.GetUtcNow());
        accounts.Update(account);
        return new Receipt(command.PaymentNo, account.Balance);
    }
}

/// <summary>将每次成功变更登记到同一事务的独立流水表。</summary>
public sealed class LedgerWriter(IRepository<Ledger, Guid> ledger, IIdGenerator<Guid> ids) : IDomainEventHandler<Posted>
{
    public async Task HandleAsync(Posted item, CancellationToken ct) =>
        await ledger.AddAsync(new Ledger(await ids.NextAsync(ct), item.Scope, item.Channel, item.Merchant,
            item.PaymentNo, item.AccountId, item.Amount, item.Debit, item.Balance, item.OccurredAt), ct);
}

/// <summary>限定同租户和相同交易参数，从唯一明细读取已完成的回执。</summary>
public sealed class ReadReceipt(IReadRepository<Ledger, Guid> ledger, IOperationScope? scope = null)
    : ICompletedResult<PostPayment, Receipt>
{
    public async Task<Receipt> ReadAsync(PostPayment command, CancellationToken ct) =>
        await FindAsync(ledger, scope, command, ct) ?? throw new IdempotencyException(ClaimStatus.Uncertain);

    internal static async Task<Receipt?> FindAsync(IReadRepository<Ledger, Guid> rows, IOperationScope? scope,
        PostPayment command, CancellationToken ct)
    {
        var key = scope?.Key ?? "single";
        var receipts = await rows.ListAsync(x => x.Scope == key && x.Channel == command.Channel &&
            x.Merchant == command.Merchant && x.PaymentNo == command.PaymentNo,
            x => new { x.AccountId, x.Amount, x.Debit, x.PaymentNo, x.Balance }, ct);
        if (receipts.Count == 0) return null;
        var row = receipts.Single();
        if (row.AccountId != command.AccountId || row.Debit != command.Debit || row.Amount != command.Amount)
            throw new IdempotencyException(ClaimStatus.Conflict);
        return new Receipt(row.PaymentNo, row.Balance);
    }
}
