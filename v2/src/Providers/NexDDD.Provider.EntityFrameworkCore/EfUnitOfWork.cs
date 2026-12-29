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
/// <param name="session">绑定当前作用域的写上下文。</param>
/// <param name="services">解析分发器及提交参与者的作用域。</param>
/// <param name="events">本作用域共用的事件队列。</param>
internal sealed class EfUnitOfWorkManager(EfSession session, IServiceProvider services, DomainEventQueue events)
    : IUnitOfWorkManager
{
    /// <summary>事务期间提供有限的参与权限，释放时清空。</summary>
    public IUnitOfWorkContext? Current { get; private set; }

    /// <summary>固定租户后开启事务，不允许在同一上下文重复开启。</summary>
    /// <param name="ct">开始事务的取消信号。</param>
    /// <returns>由调用方负责完成及释放的工作单元。</returns>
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

/// <summary>先写入再按批分发领域事件，由外层负责最终参与者和唯一一次事务提交。</summary>
/// <param name="db">参与本次事务的唯一写上下文。</param>
/// <param name="transaction">外层持有的数据库事务。</param>
/// <param name="services">提供事件分发及事务参与者的作用域。</param>
/// <param name="events">当前操作使用的领域事件队列。</param>
/// <param name="release">事务结束时清除当前工作单元并解除租户固定。</param>
internal sealed class EfUnitOfWork(DbContext db, IDbContextTransaction transaction, IServiceProvider services,
    DomainEventQueue events, Action release) : IUnitOfWork
{
    private readonly List<Func<TransactionOutcome, ValueTask>> _finished = [];
    private TransactionOutcome _outcome = TransactionOutcome.Unknown;
    /// <summary>登记释放时的结果通知，回调失败不改变已确认的事务结果。</summary>
    /// <param name="callback">事务结束后调用的观察者。</param>
    public void OnFinished(Func<TransactionOutcome, ValueTask> callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _finished.Add(callback);
    }

    private bool _saving;
    private bool _dispatching;
    private bool _commitStarted;
    private bool _disposed;
    private Exception? _cause;
    private volatile bool _rollbackOnly;
    /// <summary>记录任一参与者对提交的否决，后续保存不可撤销。</summary>
    public bool IsRollbackOnly => _rollbackOnly;
    /// <summary>内层只取得有限的保存和回滚权限。</summary>
    internal IUnitOfWorkContext Participation => new ParticipantView(this);

    /// <summary>保留最初的失败原因，后续捕获不能恢复提交权。</summary>
    /// <param name="cause">触发否决的异常。</param>
    public void MarkRollbackOnly(Exception? cause = null)
    {
        // 失锁回调可能和业务失败同时到达，提交方看到否决时应能读取第一次写入的原因。
        if (cause != null) Interlocked.CompareExchange(ref _cause, cause, null);
        _rollbackOnly = true;
    }

    /// <summary>显式提前写入当前事务并处理事件，禁止回调直接重入保存。</summary>
    /// <param name="ct">保存的取消信号。</param>
    /// <returns>本次保存完成的任务，事务保持打开。</returns>
    public Task SaveChangesAsync(CancellationToken ct = default) => SaveAsync(false, ct);

    /// <summary>完成所有本地写入后只提交一次，发起提交后出错必须核实结果。</summary>
    /// <param name="ct">保存和提交的取消信号。</param>
    /// <returns>已确认提交时完成的任务。</returns>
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

    /// <summary>区分外层完成、主动保存和内层命令正常返回，只允许事件中的命令触发嵌套保存。</summary>
    /// <param name="final">是否由事务所有者完成关键登记。</param>
    /// <param name="ct">传入每轮写入及事件分发的取消信号。</param>
    /// <param name="command">当前保存是否由嵌套命令管线发起。</param>
    /// <returns>所有批次处理结束时完成，任一步失败都否决事务。</returns>
    private async Task SaveAsync(bool final, CancellationToken ct, bool command = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_commitStarted)
            throw new InvalidOperationException("已经发起提交。");
        var nested = _saving;
        if (nested && !(command && _dispatching))
        {
            var failure = new InvalidOperationException("保存期间不能重新进入保存流程。");
            MarkRollbackOnly(failure);
            throw failure;
        }

        _saving = true;
        try
        {
            EnsureWritable(ct);
            await events.DrainAfterSaveAsync(services.GetRequiredService<IDomainEventDispatcher>(),
                TrackSources, SaveBatchAsync, ct);
            _dispatching = false;
            EnsureWritable(ct);
            if (final)
            {
                foreach (var participant in services.GetServices<IUnitOfWorkParticipant>().OrderBy(p => p is IFinalRegistration))
                {
                    await participant.BeforeCommitAsync(ct);
                    EnsureWritable(ct);
                }
            }
            // 内层也要在返回前写入派生记录。最终完成时在待发消息登记后落库，审计失败会一并回滚。
            await FlushAsync(ct);
        }
        catch (Exception ex)
        {
            MarkRollbackOnly(ex);
            throw;
        }
        finally
        {
            _saving = nested;
            _dispatching = nested;
        }
    }

    /// <summary>保存前保留事件来源，删除的实体在数据库写入后可能已经退出跟踪。</summary>
    private void TrackSources()
    {
        _dispatching = false;
        foreach (var entry in db.ChangeTracker.Entries())
            if (entry.Entity is IDomainEventSource { PendingEvents.Count: > 0 } source)
                events.Track(source);
    }

    /// <summary>只有写入结束之后，事件中的命令才能发起下一个保存批次。</summary>
    /// <param name="ct">当前保存的取消信号。</param>
    /// <returns>数据库写入成功且工作单元仍可用时完成。</returns>
    private async Task SaveBatchAsync(CancellationToken ct)
    {
        EnsureWritable(ct);
        await FlushAsync(ct);
        _dispatching = true;
    }

    /// <summary>只写入实际变更，在每个批次统一映射乐观并发异常。</summary>
    /// <param name="ct">数据库调用的取消信号。</param>
    /// <returns>本批写入完成或无变更时完成的任务。</returns>
    private async Task FlushAsync(CancellationToken ct)
    {
        try
        {
            if (db.ChangeTracker.HasChanges())
            {
                // 本工作单元的任一批次失败都会否决整笔事务，不会回退到单个保存点继续提交。
                // 只在框架持有的本次写入期间关闭自动保存点，保留外部事务与直接保存的原始配置。
                var database = db.Database;
                var previous = database.AutoSavepointsEnabled;
                try
                {
                    database.AutoSavepointsEnabled = false;
                    await db.SaveChangesAsync(ct);
                }
                finally { database.AutoSavepointsEnabled = previous; }
            }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConcurrencyConflictException(ex);
        }
        EnsureWritable(ct);
    }

    /// <summary>在写入及提交前校验取消信号、回滚状态与当前事务所有权。</summary>
    /// <param name="ct">本次操作的取消信号。</param>
    private void EnsureWritable(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRollbackOnly)
            throw new RollbackOnlyException(_cause);
        if (db.Database.CurrentTransaction != transaction)
            throw new InvalidOperationException("工作单元与当前数据库事务不一致。");
    }

    /// <summary>回滚尚未尝试提交的事务，释放队列和跟踪状态，最后通知参与者。</summary>
    /// <returns>资源和结果回调处理完毕后完成的任务。</returns>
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
    /// <param name="owner">拥有唯一提交权的外层工作单元。</param>
    private sealed class ParticipantView(EfUnitOfWork owner) : IUnitOfWorkContext, INestedCommandSave
    {
        /// <summary>命令返回前在外层事务内处理新事件，允许由事件发起的内层命令完成。</summary>
        /// <param name="ct">当前命令的取消信号。</param>
        /// <returns>本次保存完成的任务，不提交外层事务。</returns>
        public Task SaveCommandAsync(CancellationToken ct) => owner.SaveAsync(false, ct, command: true);

        /// <summary>将内层观察者挂接到最终的事务结束通知。</summary>
        /// <param name="callback">接收实际结果的回调。</param>
        public void OnFinished(Func<TransactionOutcome, ValueTask> callback) => owner.OnFinished(callback);
        /// <summary>共享最外层的提交否决状态。</summary>
        public bool IsRollbackOnly => owner.IsRollbackOnly;
        /// <summary>将本次失败通知拥有者，阻止部分提交。</summary>
        /// <param name="cause">导致失败的原因。</param>
        public void MarkRollbackOnly(Exception? cause = null) => owner.MarkRollbackOnly(cause);
        /// <summary>委托外层提前保存，遵循相同的重入保护。</summary>
        /// <param name="ct">保存的取消信号。</param>
        /// <returns>本批次写入的任务。</returns>
        public Task SaveChangesAsync(CancellationToken ct = default) => owner.SaveChangesAsync(ct);
    }
}
