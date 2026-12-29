namespace NexDDD.UnitOfWork;

/// <summary>区分事务已确认提交、回滚与结果未知，供外部组件释放资源或唤醒调度。</summary>
public enum TransactionOutcome
{
    /// <summary>已确认事务回滚，未产生本次事务内的持久化效果。</summary>
    RolledBack,
    /// <summary>已确认事务提交，后续资源释放不能撤销业务结果。</summary>
    Committed,
    /// <summary>提交结果尚未确认，需通过持久化证据核实。</summary>
    Unknown
}

/// <summary>供内层操作提前保存或否决提交，参与者没有独立提交权限。</summary>
public interface IUnitOfWorkContext
{
    /// <summary>登记事务边界结束后的回调，以确认提交、回滚或未知结果；回调不拥有再次提交的权限。</summary>
    /// <param name="callback">在事务结束时接收确认结果的异步回调。</param>
    void OnFinished(Func<TransactionOutcome, ValueTask> callback);
    /// <summary>当前事务是否已失去提交资格，即使调用方捕获原异常也不能恢复提交。</summary>
    bool IsRollbackOnly { get; }
    /// <summary>否决当前工作单元后续提交，并可记录首次失败原因；内层失败即使被捕获也应传播此状态。</summary>
    /// <param name="cause">用于追踪失败来源的可选内部异常。</param>
    void MarkRollbackOnly(Exception? cause = null);
    /// <summary>在仍打开的事务内处理领域事件并提前保存，调用成功不代表事务已提交，最终仍可能整体回滚。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task SaveChangesAsync(CancellationToken ct = default);
}

/// <summary>由支持命令级保存的工作单元参与视图实现，允许管线在内层命令返回前写入并处理本次事件。</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface INestedCommandSave
{
    /// <summary>只完成本次命令的写入和事件分发。失败时共享事务必须回滚，成功也不授予提交权。</summary>
    /// <param name="ct">命令的取消信号。</param>
    /// <returns>本批事件及其写入结束时完成的任务。</returns>
    Task SaveCommandAsync(CancellationToken ct);
}

/// <summary>仅最外层调用方持有的事务完成与释放入口。</summary>
public interface IUnitOfWork : IUnitOfWorkContext, IAsyncDisposable
{
    /// <summary>由外层负责人完成领域事件、参与者登记及最终保存并提交；未知提交必须交给调用方核实。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task CompleteAsync(CancellationToken ct = default);
}

/// <summary>维护当前作用域内唯一的写入边界，手动和自动调用共享同一状态。</summary>
public interface IUnitOfWorkManager
{
    /// <summary>当前作用域正在使用的写入边界，尚未开启或结束后为空。</summary>
    IUnitOfWorkContext? Current { get; }
    /// <summary>建立当前作用域的写入边界，返回由外层负责人完成并异步释放的工作单元。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>需要由外层负责人最终完成并异步释放的工作单元。</returns>
    ValueTask<IUnitOfWork> BeginAsync(CancellationToken ct = default);
}

/// <summary>在外层最终保存时登记同事务的关键变更，失败将终止提交。</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface IUnitOfWorkParticipant
{
    /// <summary>在最终提交前登记同事务关键变更，任一参与者失败均应阻止业务提交，提前保存不调用。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task BeforeCommitAsync(CancellationToken ct);
}

/// <summary>在普通参与者完成后登记最终消息，防止后续参与者新加入的消息被遗漏。</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
public interface IFinalRegistration : IUnitOfWorkParticipant;

/// <summary>事务已被否决，保留首次失败原因以便追踪。</summary>
/// <param name="cause">用于追踪失败来源的可选内部异常。</param>
public sealed class RollbackOnlyException(Exception? cause) : InvalidOperationException("工作单元只能回滚。", cause);

/// <summary>提交已发出但未确认，调用方必须核实持久化证据后才能决定是否重试。</summary>
/// <param name="cause">用于追踪失败来源的可选内部异常。</param>
public sealed class CommitOutcomeUnknownException(Exception cause) : Exception("提交结果待核实。", cause);

/// <summary>报告条件写入版本冲突，业务可在确认回滚后使用全新作用域重新执行。</summary>
/// <param name="cause">用于追踪失败来源的可选内部异常。</param>
public sealed class ConcurrencyConflictException(Exception cause) : Exception("数据版本已变化。", cause)
{
    /// <summary>确认本次冲突事务已回滚的管理器弱引用，仅供受控重试核对证据。</summary>
    internal WeakReference<IUnitOfWorkManager>? RolledBackBy { get; set; }
}
