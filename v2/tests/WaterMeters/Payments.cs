using System.Globalization;
using NexDDD.Identity;
using NexDDD.UnitOfWork;

/// <summary>单渠道合成充值，支付号在每个租户内唯一，参数冲突不得返回回执。</summary>
sealed record Charge(long Account, string Payment, decimal Amount) : ICommand<decimal>
{
    public string Fingerprint => IdempotencyRule.Digest(Account.ToString(CultureInfo.InvariantCulture),
        Amount.ToString("G29", CultureInfo.InvariantCulture));
}

/// <summary>按稳定支付号申请执行资格，账户写入并发由另一条策略负责。</summary>
sealed class PaymentKey : IIdempotencyPolicy<Charge>
{
    public IdempotencyRule Describe(Charge charge) => new("water.credit", charge.Payment, charge.Fingerprint);
}

/// <summary>按已授权租户重读持久流水，先核实参数再返回历史余额。</summary>
sealed class History(IRepository<Posting, Guid> postings, ICurrentContext user) : ICompletedResult<Charge, decimal>
{
    public async Task<decimal?> Find(Charge c, CancellationToken ct)
    {
        if (user.Actor.Id != "cashier") throw new UnauthorizedAccessException();
        var prior = await postings.SingleOrDefaultAsync(p => p.Payment == c.Payment, ct);
        if (prior == null) return null;
        if (prior.TenantId != user.RequireId() || prior.Amount != c.Amount || prior.Account != c.Account)
            throw new IdempotencyException(ClaimStatus.Conflict);
        return prior.Receipt;
    }

    public async Task<decimal> ReadAsync(Charge c, CancellationToken ct) =>
        await Find(c, ct) ?? throw new IdempotencyException(ClaimStatus.Uncertain);
}

/// <summary>同事务写余额、支付流水及待发通知。历史支付不重复发消息。</summary>
sealed class Credit(IRepository<MeterAccount, long> accounts, IRepository<Posting, Guid> entries,
    IIdGenerator<Guid> ids, ICurrentTenant tenant, History history, IIntegrationPublisher publisher,
    IUnitOfWorkManager units) : ICommandHandler<Charge, decimal>
{
    public async Task<decimal> HandleAsync(Charge c, CancellationToken ct)
    {
        var attempt = Client.Current.Value!;
        attempt.Calls++;
        attempt.Outcome = null;
        units.Current!.OnFinished(state => { attempt.Outcome = state; return ValueTask.CompletedTask; });
        if (await history.Find(c, ct) is { } receipt) return receipt;
        var account = await accounts.GetAsync(c.Account, ct);
        if (account.TenantId != tenant.RequireId()) throw new UnauthorizedAccessException();
        account.Credit(c.Amount);
        accounts.Update(account);
        var now = DateTimeOffset.UtcNow;
        await entries.AddAsync(new Posting(await ids.NextAsync(ct), c.Account, account.Merchant, c.Payment,
            now, c.Amount, account.Balance), ct);
        await publisher.PublishAsync(new Credited(c.Payment, c.Account, c.Amount, account.Balance), now,
            correlationId: c.Payment, ct: ct);
        return account.Balance;
    }
}

/// <summary>一次外部调用的尝试数与事务结论，跨重试保留并与其他请求隔离。</summary>
sealed class Attempt
{
    public int Calls;
    public long Began, Committed;
    public int Rollbacks;
    public double TransactionMs;
    public TransactionOutcome? Outcome;
}

/// <summary>每次请求独立授权，确认回滚的版本冲突由框架重算，其余重复仅在新作用域查证。</summary>
sealed class Client(IHost host)
{
    internal static readonly AsyncLocal<Attempt?> Current = new();
    internal int Processing, Unique, Unknown;

    internal async Task<T> Scope<T>(long tenant, string user, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, user));
        using var target = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(tenant));
        return await action(sp);
    }

    internal static bool Recheck(Exception? cause, TransactionOutcome? outcome) =>
        cause is PostgresException { SqlState: "23505", ConstraintName: "payment_unique" } &&
        outcome == TransactionOutcome.RolledBack;

    internal async Task<decimal> Pay(long tenant, Charge c, CancellationToken ct, string user = "cashier",
        Attempt? attempt = null)
    {
        if (user != "cashier") throw new UnauthorizedAccessException();
        ArgumentException.ThrowIfNullOrWhiteSpace(c.Payment);
        Current.Value = attempt ?? new Attempt();
        try
        {
            return await Scope(tenant, user, sp => sp.GetRequiredService<IConcurrencyRetry>().SendAsync(c, 64, ct));
        }
        catch (IdempotencyException e) when (e.Status == ClaimStatus.Processing)
        {
            Interlocked.Increment(ref Processing);
        }
        catch (DbUpdateException e) when (Recheck(e.InnerException, Current.Value.Outcome))
        {
            Interlocked.Increment(ref Unique);
        }
        catch (Exception e) when (e is CommitOutcomeUnknownException or
            IdempotencyException { Status: ClaimStatus.Uncertain or ClaimStatus.LostOwnership })
        {
            Interlocked.Increment(ref Unknown);
        }
        finally { Current.Value = null; }
        for (var n = 0; n < 100; n++)
        {
            if (await Scope(tenant, user, sp => sp.GetRequiredService<History>().Find(c, ct)) is { } value) return value;
            await Task.Delay(50, ct);
        }
        throw new IdempotencyException(ClaimStatus.Uncertain);
    }
}
