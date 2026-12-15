using System.Data;
using System.Globalization;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Core.Events;
using Npgsql;

if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("仅用于隔离迁移演练。");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
};
var services = new ServiceCollection();
services.AddSingleton(connection);
services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<DelayedCallback>());
await using var host = services.BuildServiceProvider();
var result = await host.GetRequiredService<IMediator>().Send(
    new DelayedCallback("P", "M", "cutover", 1, decimal.Parse(args.Single(), CultureInfo.InvariantCulture)));
Console.WriteLine(result);

/// <summary>用真实 1.x 命令契约承载旧渠道的迟到支付回调。</summary>
internal sealed record DelayedCallback(string Channel, string Merchant, string Number, long Account, decimal Amount)
    : ICommand<string>;

/// <summary>在旧入口校验写入权和跨版本唯一流水，只返回已核实的原回执，缺少证据时暂停处理。</summary>
internal sealed class Reconcile(NpgsqlConnectionStringBuilder connection) : ICommandHandler<DelayedCallback, string>
{
    public async Task<string> Handle(DelayedCallback callback, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connection.ConnectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var gate = new NpgsqlCommand("SELECT writer FROM cutover WHERE tenant = 1 FOR UPDATE", db, tx);
        if (await gate.ExecuteScalarAsync(ct) as string != "legacy") return "已暂停";
        await using var query = new NpgsqlCommand("""
            SELECT "AccountId", "Amount", "Balance", "Debit" FROM "Ledger"
            WHERE "Scope" = 'tenant/1' AND "Channel" = @channel AND "Merchant" = @merchant AND "PaymentNo" = @number
            """, db, tx);
        query.Parameters.AddWithValue("channel", callback.Channel);
        query.Parameters.AddWithValue("merchant", callback.Merchant);
        query.Parameters.AddWithValue("number", callback.Number);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return "待核实";
        if (reader.GetInt64(0) != callback.Account || reader.GetDecimal(1) != callback.Amount || reader.GetBoolean(3))
            return "参数冲突";
        var balance = reader.GetDecimal(2);
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("原流水不唯一。");
        await reader.CloseAsync();
        await tx.CommitAsync(ct);
        return "原回执 " + balance.ToString("F2", CultureInfo.InvariantCulture);
    }
}
