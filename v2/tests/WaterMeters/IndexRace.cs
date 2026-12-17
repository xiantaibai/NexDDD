using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NexDDD.UnitOfWork;

/// <summary>暂停首查未命中的回调，让独立的旧写入路径先提交。检查重读时的事务结论和上下文。</summary>
sealed class IndexRace(Attempt loser) : DbCommandInterceptor
{
    private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DbContext? _original;
    private int _reads;
    private PostgresException? _collision;

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
        DbDataReader result, CancellationToken ct = default)
    {
        if (!command.CommandText.Contains("FROM \"Posting\"")) return result;
        if (Client.Current.Value == loser)
        {
            Check(_original == null && !result.HasRows, "只允许一次初查");
            _original = data.Context;
            _read.SetResult();
            await _resume.Task.WaitAsync(ct);
        }
        else if (Client.Current.Value == null)
        {
            Check(data.Context != null && data.Context != _original &&
                loser.Outcome == TransactionOutcome.RolledBack, "确认回滚后以新上下文复查");
            _reads++;
        }
        return result;
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData data, CancellationToken ct = default)
    {
        if (Client.Current.Value == loser && data.Exception is PostgresException e) _collision = e;
        return Task.CompletedTask;
    }

    internal static async Task Run(string file)
    {
        var attempt = new Attempt();
        var probe = new IndexRace(attempt);
        using var host = Create(probe);
        var client = new Client(host);
        await Book.Init(client);
        await Book.Seed(client, 11, 701, 702);
        var opening = await Book.Balances();
        await Start(host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var request = new Charge(701, "legacy", 100);
        var pending = client.Pay(11, request, ct, attempt: attempt);
        await Task.WhenAny(pending, probe._read.Task).WaitAsync(ct);
        if (pending.IsCompleted) throw new InvalidOperationException("未进入预定竞争窗口", pending.Exception);
        try
        {
            // 模拟不共享新幂等占位的旧写入者。仍走真实授权、工作单元、领域行为和同事务消息。
            await client.Scope(11, "cashier", async sp =>
            {
                Client.Current.Value = new Attempt();
                await using var unit = await sp.GetRequiredService<IUnitOfWorkManager>().BeginAsync(ct);
                var receipt = await ActivatorUtilities.CreateInstance<Credit>(sp).HandleAsync(request, ct);
                Check(receipt == 300, "旧写入者回执");
                await unit.CompleteAsync(ct);
                return receipt;
            });
        }
        finally { probe._resume.SetResult(); }
        var historical = await pending;
        Check(client.Unique == 1 && probe._reads == 1 && historical == 300 && attempt.Calls == 1 &&
            Client.Recheck(probe._collision, attempt.Outcome), "支付唯一索引只在确认回滚后读取");
        Check(!Client.Recheck(probe._collision, TransactionOutcome.Unknown) &&
            !Client.Recheck(probe._collision, null) && !Client.Recheck(probe._collision, TransactionOutcome.Committed),
            "同一真实异常缺少回滚确认时不得走唯一冲突兜底");

        await Book.Sql("CREATE UNIQUE INDEX unrelated_amount ON \"Posting\" (\"TenantId\",\"Amount\")");
        var other = new Attempt();
        try
        {
            await client.Pay(11, new Charge(702, "unrelated", 100), ct, attempt: other);
            throw new InvalidOperationException("其他索引冲突被误判为成功");
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: "23505", ConstraintName: "unrelated_amount" })
        {
            Check(other.Outcome == TransactionOutcome.RolledBack && probe._reads == 1 && client.Unique == 1,
                "无关约束必须回滚并原样上抛");
        }
        await Delivery.Wait(11, request.Payment, "device");
        await Delivery.Wait(11, request.Payment, "report");
        await Book.Ack(11, request);
        var facts = await Book.Reconcile(opening, [new Payment(11, request, historical)]);
        await host.StopAsync();
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new
        {
            constraint = probe._collision!.ConstraintName, state = probe._collision.SqlState, client.Unique,
            reads = probe._reads, outcome = attempt.Outcome.ToString(), unrelatedRejected = true,
            withoutRollbackRejected = true, facts
        }));
    }
}
