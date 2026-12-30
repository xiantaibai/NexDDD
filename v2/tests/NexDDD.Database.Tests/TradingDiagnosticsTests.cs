using Microsoft.Extensions.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.Locking;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Tests.Contracts;
using NexDDD.UnitOfWork;

namespace NexDDD.Database.Tests;

/// <summary>用真实提交和相互竞争的写入验证诊断分类不能改变账务结果或放宽重试边界。</summary>
public sealed partial class TradingTests
{
    /// <summary>在提交确认后抛出监听异常，确认成功仍返回原回执，失败扣费仍报告业务拒绝。</summary>
    /// <returns>检查一次成功、一次重放与一次余额不足后的余额、版本和流水。</returns>
    [DatabaseFact]
    public async Task BrokenCommitListenerCannotTurnSuccessIntoUncertainOrHideRollback()
    {
        using var probe = new DecisionProbe(breakCommit: true);
        await using var host = QueuedHost();
        var debit = new PostPayment(22, "P", "M", "receipt", 80, true);
        var receipt = await Send(host, debit);
        Assert.Equal(120, receipt.Balance);
        Assert.Equal(receipt, await Send(host, debit));
        await Assert.ThrowsAsync<DomainException>(() =>
            Send(host, debit with { PaymentNo = "rejected", Amount = 150 }));
        Assert.Equal(1, probe.CommitCallbacks);
        Assert.Equal(new[] { "acquired", "completed", "acquired" }, probe.Results("command.claim"));
        await AssertState(host, 22, 120, 1);
    }

    /// <summary>同类冲突在事务前没有回滚凭据，事务内确认回滚后也必须遵守重试上限。</summary>
    /// <returns>验证两种拒绝原因各上报一次，并核实只有竞争获胜的一笔真正生效。</returns>
    [DatabaseFact]
    public async Task RetryDecisionsDistinguishMissingRollbackFromExhaustedBudget()
    {
        using var probe = new DecisionProbe();
        var command = new PostPayment(23, "P", "M", "contender", 9);
        var services = new ServiceCollection();
        var conflict = new ConcurrencyConflictException(new InvalidOperationException("模拟事务前的版本冲突"));
        services.AddTrading(TestDatabase.Configure).AddCommandQueue<PostPayment>(_ => throw conflict);
        await using var early = services.BuildServiceProvider(true);
        await using var before = early.CreateAsyncScope();
        var retry = before.ServiceProvider.GetRequiredService<IConcurrencyRetry>();
        Assert.Same(conflict, await Assert.ThrowsAsync<ConcurrencyConflictException>(() => retry.SendAsync(command, 2)));

        var gate = new Gate();
        await using var loser = QueuedHost(gate);
        await using var winner = QueuedHost();
        await using var scope = loser.CreateAsyncScope();
        var first = scope.ServiceProvider.GetRequiredService<IConcurrencyRetry>().SendAsync(command, 0);
        await gate.Ready(first);
        try
        {
            Assert.Equal(201, (await Send(winner, command with { PaymentNo = "winner", Amount = 1 })).Balance);
        }
        finally { gate.Resume(); }
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => first);
        Assert.Equal(new[] { "unverified", "exhausted" }, probe.Results("command.retry"));
        await AssertState(winner, 23, 201, 1);
    }
}
