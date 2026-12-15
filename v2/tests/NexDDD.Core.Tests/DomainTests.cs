using NexDDD.Domain;

namespace NexDDD.Core.Tests;

/// <summary>脱离宿主和存储，验证标识、金额不变量、事件交接及值语义。</summary>
public sealed class DomainTests
{
    [Fact]
    public void StrongIdIsAvailableBeforePersistenceAndEventsAreTakenOnce()
    {
        var id = new AccountId(42);
        var account = new Account(id);
        account.Credit(10);
        account.Credit(5);
        Assert.Equal(2, account.PendingEvents.Count);
        var first = account.TakeEvents();
        Assert.Empty(account.PendingEvents);
        Assert.Empty(account.TakeEvents());

        account.Credit(7);
        Assert.Equal(id, account.Id);
        Assert.Equal(0, account.Version);
        Assert.Equal(22, account.Balance);
        Assert.Equal<IDomainEvent>([new Credited(id, 10), new Credited(id, 5)], first);
        Assert.Equal(new Credited(id, 7), Assert.Single(account.TakeEvents()));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void InvalidAmountDoesNotChangeBalanceOrRaiseAnEvent(int amount)
    {
        var account = new Account(new AccountId(7));
        var ex = Assert.Throws<DomainException>(() => account.Credit(amount));
        Assert.Equal("Account.InvalidAmount", ex.Error.Code);
        Assert.Equal("金额必须为正数。", ex.Message);
        Assert.Equal((decimal)amount, Assert.Single(ex.Arguments));
        Assert.Equal(0, account.Balance);
        Assert.Empty(account.PendingEvents);
    }

    [Fact]
    public void IdentityIsExplicitAndIndependentOfEventSupport()
    {
        IAggregateRoot<long> legacy = new ExistingEntity(9);
        Assert.Equal(9, legacy.Id);
        Assert.False(legacy is IDomainEventSource);
        Assert.Equal(9, new Order(9).Id);
        Assert.Throws<ArgumentNullException>(() => new NamedEntity(null!));
    }

    [Fact]
    public void ValueEqualityIncludesRuntimeTypeAndNullableComponents()
    {
        var money = new Money(10, null);
        var other = new Money(10, null);
        Assert.Equal(money, other);
        Assert.Equal(money.GetHashCode(), other.GetHashCode());
        Assert.Equal(money, money.GetCopy());
        Assert.NotEqual(money, new Money(10, "CNY"));
        Assert.NotEqual(money, new Money(5, null));
        Assert.NotEqual<ValueObject>(money, new Price(10, null));
    }

    /// <summary>限制账户标识不能误用其他实体的标识。</summary>
    private readonly record struct AccountId(long Value);

    /// <summary>保存发生入账时的账户和金额快照。</summary>
    private sealed record Credited(AccountId Id, decimal Amount) : IDomainEvent;

    /// <summary>在入账前检查金额并记录每一次成功变更。</summary>
    private sealed class Account(AccountId id) : AggregateRoot<AccountId>(id), IHasVersion
    {
        public decimal Balance { get; private set; }
        public long Version { get; private set; }

        public void Credit(decimal amount)
        {
            if (amount <= 0)
                throw new DomainException(new ErrorDefinition("Account.InvalidAmount", "金额必须为正数。"), amount);

            Balance += amount;
            Raise(new Credited(Id, amount));
        }
    }

    /// <summary>模拟仅通过接口接入的旧业务模型。</summary>
    private sealed record ExistingEntity(long Id) : IAggregateRoot<long>;

    /// <summary>演示显式提供长整型标识无需生成器。</summary>
    private sealed class Order(long id) : AggregateRoot(id);

    /// <summary>用于验证引用类型标识的空值检查。</summary>
    private sealed class NamedEntity(string id) : Entity<string>(id);

    /// <summary>按金额和币种比较，允许币种尚未确定。</summary>
    private class Money(decimal amount, string? currency) : ValueObject
    {
        protected override IEnumerable<object?> GetEqualityComponents() => [amount, currency];
    }

    /// <summary>验证相同成员在不同业务类型下不应相等。</summary>
    private sealed class Price(decimal amount, string? currency) : Money(amount, currency);
}
