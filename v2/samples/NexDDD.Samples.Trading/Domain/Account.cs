using NexDDD.Domain;

namespace NexDDD.Samples.Trading.Domain;

/// <summary>在账户边界内检查人民币精度和余额，变更成功时记录不可变快照。</summary>
public sealed class Account(long id, decimal balance) : AuditedAggregateRoot<long>(id), IHasVersion
{
    public decimal Balance { get; private set; } = CheckAmount(balance, true);
    public long Version { get; private set; }

    public void Post(string scope, string channel, string merchant, string paymentNo, decimal amount,
        bool debit, DateTimeOffset instant)
    {
        CheckAmount(amount, false);
        if (debit && Balance < amount)
            throw new DomainException(new("Trading.InsufficientFunds", "余额不足。"));
        Balance = checked(Balance + (debit ? -amount : amount));
        Raise(new Posted(scope, channel, merchant, paymentNo, Id, amount, debit, Balance, instant.ToUniversalTime()));
    }

    private static decimal CheckAmount(decimal amount, bool allowZero)
    {
        if (amount < 0 || (!allowZero && amount == 0) || decimal.Round(amount, 2) != amount)
            throw new DomainException(new("Trading.InvalidAmount", "金额无效。"), amount);
        return amount;
    }
}

/// <summary>保存入账或扣费时的业务事实，后续处理无需重新查询余额。</summary>
public sealed record Posted(string Scope, string Channel, string Merchant, string PaymentNo, long AccountId,
    decimal Amount, bool Debit, decimal Balance, DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>以业务键保证同一支付只产生一笔明细，保留交易时的余额。</summary>
public sealed record Ledger(Guid Id, string Scope, string Channel, string Merchant, string PaymentNo,
    long AccountId, decimal Amount, bool Debit, decimal Balance, DateTimeOffset OccurredAt) : IAggregateRoot<Guid>, IHasOccurrenceTime;
