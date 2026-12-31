using NexDDD.Diagnostics;
using DotNetCore.CAP;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using NexDDD.DependencyInjection;
using NexDDD.Integration;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.UnitOfWork;
using Npgsql;

namespace NexDDD.Provider.Cap.PostgreSql;

/// <summary>把 CAP 登记绑定到已开启的业务事务，EF 保持唯一提交权，确认提交后再通知 CAP。</summary>
internal sealed class CapOutbox(IServiceProvider services, IUnitOfWorkManager manager, ICapPublisher publisher,
    IDispatcher dispatcher, IDataStorage storage, IOptions<PostgreSqlOptions> settings) : ITransactionalOutbox
{
    /// <summary>核对发件箱与业务写库后在当前事务登记消息，取消或库不匹配会中止登记，由工作单元决定回滚。</summary>
    public async Task RegisterAsync(IReadOnlyList<IntegrationEnvelope> messages, CancellationToken ct)
    {
        using var measurement = NexDiagnostics.Begin("cap.register");
        var db = services.GetWriteDbContext();
        var unit = manager.Current;
        if (unit is null || unit.IsRollbackOnly || publisher.Transaction != null ||
            storage.GetType().Assembly != typeof(PostgreSqlCapTransaction).Assembly ||
            db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction { Connection: { } connection } transaction)
            throw new InvalidOperationException("CAP 要求匹配的 PostgreSQL 业务事务。");
        var target = new NpgsqlConnectionStringBuilder(settings.Value.ConnectionString);
        if (connection.Database != target.Database || connection.Host != target.Host || connection.Port != target.Port)
            throw new InvalidOperationException("CAP 调度库与业务写入库不一致。");
        var registration = new Registration(dispatcher) { DbTransaction = transaction, AutoCommit = false };
        unit.OnFinished(registration.FinishAsync);
        publisher.Transaction = registration;
        try
        {
            foreach (var message in messages)
                await publisher.PublishAsync(message.Topic, message, cancellationToken: ct);
        }
        finally
        {
            publisher.Transaction = null;
        }
        measurement.Succeed();
    }

    /// <summary>只在确认提交后刷新 CAP 内存队列，退出时解除对 EF 所有事务的引用。</summary>
    /// <param name="dispatcher">接收已经持久化消息的 CAP 调度器。</param>
    private sealed class Registration(IDispatcher dispatcher) : PostgreSqlCapTransaction(dispatcher)
    {
        /// <summary>只在确认提交后刷新消息，始终解除事务引用并释放登记对象。</summary>
        /// <param name="outcome">工作单元的最终结论，回滚和未知结果都不能提前转交消息。</param>
        /// <returns>转交及清理结束后完成。转交异常交给事务结束通知处理，不改变已提交的账务结果。</returns>
        internal async ValueTask FinishAsync(TransactionOutcome outcome)
        {
            try
            {
                if (outcome != TransactionOutcome.Committed) return;
                using var measurement = NexDiagnostics.Begin("cap.flush");
                await FlushAsync();
                measurement.Succeed();
            }
            finally
            {
                DbTransaction = null;
                Dispose();
            }
        }
    }
}

/// <summary>注册 PostgreSQL 专用适配，并在启动时核实 CAP 及工作单元的必要能力。</summary>
public static class CapPostgresExtensions
{
    /// <summary>为 PostgreSQL 登记事务发件箱和启动时的必要依赖检查，返回当前注册入口。</summary>
    public static INexDddBuilder AddCapPostgresTransaction(this INexDddBuilder builder) =>
        builder.RequireProvider<ICapPublisher>().RequireProvider<IUnitOfWorkManager>()
            .RequireProvider<IDataStorage>().RequireProvider<IDispatcher>().AddProvider<ITransactionalOutbox, CapOutbox>();
}
