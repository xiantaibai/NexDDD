namespace NexDDD.UnitOfWork;

/// <summary>区分事务已确认提交、回滚与结果未知，供外部组件释放资源或唤醒调度。</summary>
public enum TransactionOutcome { RolledBack, Committed, Unknown }

/// <summary>供内层操作提前保存或否决提交，参与者没有独立提交权限。</summary>
public interface IUnitOfWorkContext
{
    void OnFinished(Func<TransactionOutcome, ValueTask> callback);
    bool IsRollbackOnly { get; }
    void MarkRollbackOnly(Exception? cause = null);
    Task SaveChangesAsync(CancellationToken ct = default);
}

/// <summary>仅最外层调用方持有的事务完成与释放入口。</summary>
public interface IUnitOfWork : IUnitOfWorkContext, IAsyncDisposable
{
    Task CompleteAsync(CancellationToken ct = default);
}

/// <summary>维护当前作用域内唯一的写入边界，手动和自动调用共享同一状态。</summary>
public interface IUnitOfWorkManager
{
    IUnitOfWorkContext? Current { get; }
    ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct = default);
}

/// <summary>在外层最终保存时登记同事务的关键变更，失败将终止提交。</summary>
public interface IUnitOfWorkParticipant
{
    Task BeforeCommitAsync(CancellationToken ct);
}

/// <summary>在普通参与者完成后登记最终消息，防止后续参与者新加入的消息被遗漏。</summary>
public interface IFinalRegistration : IUnitOfWorkParticipant;

/// <summary>事务已被否决，保留首次失败原因以便追踪。</summary>
public sealed class RollbackOnlyException(Exception? cause) : InvalidOperationException("工作单元只能回滚。", cause);

/// <summary>提交已发出但未确认，调用方必须核实持久化证据后才能决定是否重试。</summary>
public sealed class CommitOutcomeUnknownException(Exception cause) : Exception("提交结果待核实。", cause);

/// <summary>报告条件写入版本冲突，业务可在确认回滚后使用全新作用域重新执行。</summary>
public sealed class ConcurrencyConflictException(Exception cause) : Exception("数据版本已变化。", cause)
{
    internal WeakReference<IUnitOfWorkManager>? RolledBackBy { get; set; }
}
