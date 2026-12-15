using NexDDD.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在单个 EF 上下文上建立事务，并管理该作用域的参与视图。</summary>
internal sealed class EfUnitOfWorkManager(EfSession session, IServiceProvider services, DomainEventQueue events)
    : IUnitOfWorkManager
{
    public IUnitOfWorkContext? Current { get; private set; }

    public async ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct = default)
    {
        var db = session.Context;
        if (Current is not null || db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("当前写上下文已处于事务中。");

        var pin = services.GetService<ITenantScope>()?.Pin();
        IDbContextTransaction transaction;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(ct);
        }
        catch
        {
            pin?.Dispose();
            throw;
        }
        var unit = new EfUnitOfWork(db, transaction, services, events, () =>
        {
            Current = null;
            pin?.Dispose();
        });
        Current = unit.Participation;
        return unit;
    }
}

/// <summary>提前保存时只分发当前事件并写入，最终提交前才执行关键参与者。</summary>
internal sealed class EfUnitOfWork(DbContext db, IDbContextTransaction transaction, IServiceProvider services,
    DomainEventQueue events, Action release) : IUnitOfWork
{
    private readonly List<Func<TransactionOutcome, ValueTask>> _finished = [];
    private TransactionOutcome _outcome = TransactionOutcome.Unknown;
    public void OnFinished(Func<TransactionOutcome, ValueTask> callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _finished.Add(callback);
    }

    private bool _saving;
    private bool _commitStarted;
    private bool _disposed;
    private Exception? _cause;
    private volatile bool _rollbackOnly;
    public bool IsRollbackOnly => _rollbackOnly;
    internal IUnitOfWorkContext Participation => new ParticipantView(this);

    public void MarkRollbackOnly(Exception? cause = null)
    {
        _rollbackOnly = true;
        _cause ??= cause;
    }

    public Task SaveChangesAsync(CancellationToken ct = default) => SaveAsync(false, ct);

    public async Task CompleteAsync(CancellationToken ct = default)
    {
        await SaveAsync(true, ct);
        ct.ThrowIfCancellationRequested();
        using var measurement = NexDiagnostics.Begin("db.commit");
        _commitStarted = true;
        try
        {
            await transaction.CommitAsync(ct);
            _outcome = TransactionOutcome.Committed;
            measurement.Succeed();
        }
        catch (Exception ex)
        {
            measurement.Unknown();
            throw new CommitOutcomeUnknownException(ex);
        }
    }

    private async Task SaveAsync(bool final, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_commitStarted)
            throw new InvalidOperationException("已经发起提交。");
        if (_saving)
        {
            var failure = new InvalidOperationException("保存期间不能重新进入保存流程。");
            MarkRollbackOnly(failure);
            throw failure;
        }
        _saving = true;
        try
        {
            EnsureWritable(ct);
            await events.DrainAsync(services.GetRequiredService<IDomainEventDispatcher>(), ct, discoverSources: () =>
            {
                foreach (var source in db.ChangeTracker.Entries().Select(e => e.Entity).OfType<IDomainEventSource>())
                    if (source.PendingEvents.Count != 0)
                        events.Track(source);
            });
            EnsureWritable(ct);
            if (final)
            {
                foreach (var participant in services.GetServices<IUnitOfWorkParticipant>().OrderBy(p => p is IFinalRegistration))
                {
                    await participant.BeforeCommitAsync(ct);
                    EnsureWritable(ct);
                }
            }
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new ConcurrencyConflictException(ex);
            }
            EnsureWritable(ct);
        }
        catch (Exception ex)
        {
            MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            _saving = false;
        }
    }

    private void EnsureWritable(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRollbackOnly)
            throw new RollbackOnlyException(_cause);
        if (db.Database.CurrentTransaction != transaction)
            throw new InvalidOperationException("工作单元与当前数据库事务不一致。");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (!_commitStarted)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _outcome = TransactionOutcome.RolledBack;
            }
        }
        finally
        {
            events.Clear();
            db.ChangeTracker.Clear();
            release();
            try { await transaction.DisposeAsync(); }
            finally
            {
                foreach (var callback in _finished)
                {
                    try { await callback(_outcome); }
                    catch (Exception)
                    {
                        services.GetService<ILogger<EfUnitOfWork>>()?.LogWarning("事务结束通知失败，事务状态 {Outcome}", _outcome);
                    }
                }
            }
        }
    }

    /// <summary>只授权内层调用提前保存和标记回滚，外层保留事务所有权。</summary>
    private sealed class ParticipantView(EfUnitOfWork owner) : IUnitOfWorkContext
    {
        public void OnFinished(Func<TransactionOutcome, ValueTask> callback) => owner.OnFinished(callback);
        public bool IsRollbackOnly => owner.IsRollbackOnly;
        public void MarkRollbackOnly(Exception? cause = null) => owner.MarkRollbackOnly(cause);
        public Task SaveChangesAsync(CancellationToken ct = default) => owner.SaveChangesAsync(ct);
    }
}
