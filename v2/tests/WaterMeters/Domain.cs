using NexDDD.Domain;

/// <summary>表户归属由租户及商户共同限定，仅允许分为最小单位的正向充值。</summary>
sealed class MeterAccount(long id, string merchant) : AggregateRoot(id), IHasTenant, IHasVersion
{
    public long? TenantId { get; private set; }
    public long Version { get; private set; }
    public string Merchant { get; private set; } = merchant;
    public decimal Balance { get; private set; } = 200;
    public void Credit(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount) throw new ArgumentOutOfRangeException(nameof(amount));
        Balance += amount;
    }
}

/// <summary>每个租户的支付号唯一，保留发生时的账户、商户和余额。</summary>
sealed class Posting(Guid id, long account, string merchant, string payment, DateTimeOffset at,
    decimal amount, decimal receipt) : AggregateRoot<Guid>(id), IHasTenant
{
    public long? TenantId { get; private set; }
    public long Account { get; private set; } = account;
    public string Merchant { get; private set; } = merchant;
    public string Payment { get; private set; } = payment;
    public DateTimeOffset At { get; private set; } = at;
    public decimal Amount { get; private set; } = amount;
    public decimal Receipt { get; private set; } = receipt;
}
