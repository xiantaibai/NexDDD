namespace NexDDD.UnitOfWork;

/// <summary>汇合命令、事件、锁和消息对当前未完成事务的否决，保留首次失败原因。</summary>
internal static class TransactionFailure
{
    /// <summary>仅否决仍允许提交的工作单元，不执行回滚或推断数据库的最终提交结果。</summary>
    /// <param name="current">调用方参与的事务上下文，没有活动事务时不执行操作。</param>
    /// <param name="cause">最早到达当前边界的失败，仍由原调用方传播。</param>
    internal static void Veto(this IUnitOfWorkContext? current, Exception cause)
    {
        if (current is { IsRollbackOnly: false }) current.MarkRollbackOnly(cause);
    }
}
