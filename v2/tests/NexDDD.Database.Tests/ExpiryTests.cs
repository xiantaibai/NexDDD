using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>验证技术幂等过期、分批清理和交易记录永久去重的不同边界。</summary>
public sealed partial class TradingTests
{
    [DatabaseFact]
    public Task StoreContract() => NexDDD.Tests.Contracts.StoreContract.Run(
        new ServiceCollection().AddTrading(TestDatabase.Configure));

    [DatabaseFact]
    public async Task OnlyExpiredCompletedRowsAreCleanedInBoundedBatches()
    {
        await using var host = Build();
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TradingContext>();
        var cleanup = sp.GetRequiredService<IDatabaseIdempotencyCleanup>();
        var past = DateTimeOffset.UtcNow.AddYears(-1);
        var records = Enumerable.Range(0, 5).Select(i => new ExecutionRecord($"cleanup{i}", $"owner{i}", null,
            i == 4 ? past.AddYears(2) : past.AddDays(i), i != 3)).ToArray();
        db.AddRange(records);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cleanup.DeleteExpiredAsync(0));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cleanup.DeleteExpiredAsync(2, new CancellationToken(true)));
        Assert.Equal(2, await cleanup.DeleteExpiredAsync(2));
        Assert.Equal(1, await cleanup.DeleteExpiredAsync(1));
        Assert.Equal(["cleanup3", "cleanup4"], await db.Set<ExecutionRecord>().Where(x => x.Key.StartsWith("cleanup"))
            .OrderBy(x => x.Key).Select(x => x.Key).ToArrayAsync());
    }

    [DatabaseFact]
    public async Task LedgerSurvivesExpiryAndDeletionForBothCreditAndDebit()
    {
        await using var host = Build();
        var credit = new PostPayment(17, "bank", "shop", "credit17", 50);
        var debit = credit with { PaymentNo = "debit17", Amount = 10, Debit = true };
        var first = await Send(host, credit);
        var second = await Send(host, debit);
        Assert.Equal(250, first.Balance);
        Assert.Equal(240, second.Balance);
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
        foreach (var payment in new[] { credit, debit })
        {
            var key = new PaymentPolicy().Describe(payment).Key("single");
            var rows = db.Set<ExecutionRecord>().Where(x => x.Key == key && x.Completed);
            var past = DateTimeOffset.UtcNow.AddDays(-1);
            Assert.Equal(1, await rows.ExecuteUpdateAsync(update => update.SetProperty(x => x.Until, past)));
            Assert.Equal(payment.Debit ? second : first, await Send(host, payment));
            Assert.Equal(1, await rows.ExecuteDeleteAsync());
            foreach (var changed in new[] { payment with { Amount = 99 }, payment with { AccountId = 18 },
                payment with { Debit = !payment.Debit } })
            {
                var conflict = await Assert.ThrowsAsync<IdempotencyException>(() => Send(host, changed));
                Assert.Equal(ClaimStatus.Conflict, conflict.Status);
            }
            Assert.Equal(payment.Debit ? second : first, await Send(host, payment));
        }
        await AssertState(host, 17, 240, 2);
        await AssertState(host, 18, 200, 0);
    }
}
