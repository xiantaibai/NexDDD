using NexDDD.Diagnostics;
using NexDDD.Dispatching;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Context;
using NexDDD.Domain;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Auditing;

/// <summary>区分返回、事务内处理、失败、取消及待核实结果，避免将内层成功视为提交。</summary>
public enum OperationOutcome
{
    /// <summary>操作已返回；外层没有仍活动的工作单元。</summary>
    Returned,
    /// <summary>本步骤已返回，但外层工作单元仍未提交。</summary>
    PendingCommit,
    /// <summary>操作因业务或技术错误失败，具体错误通过公开错误码表达。</summary>
    Failed,
    /// <summary>调用被取消，不能仅凭取消推断此前写入是否已经提交。</summary>
    Cancelled,
    /// <summary>业务是否生效尚未核实，调用方不能直接重新执行。</summary>
    Unknown
}

/// <summary>记录操作的最小元数据，不保存请求、响应、原始异常和领域参数。</summary>
/// <param name="Operation">稳定的业务操作名称，用于区分不同用例。</param>
/// <param name="Actor">经可信入口确认的操作主体。</param>
/// <param name="Tenant">本次操作已经授权的租户或平台范围。</param>
/// <param name="TraceId">用于关联本次操作的追踪标识。</param>
/// <param name="StartedAt">操作开始时的 UTC 时间点。</param>
/// <param name="Duration">使用单调时间戳计算的本次操作耗时。</param>
/// <param name="Outcome">本次操作的结果，区分返回、待提交、失败、取消及未知。</param>
/// <param name="ErrorCode">可公开且稳定的失败类别，无错误时为空。</param>
public sealed record OperationAudit(string Operation, Actor Actor, TenantScope Tenant, string? TraceId,
    DateTimeOffset StartedAt, TimeSpan Duration, OperationOutcome Outcome, string? ErrorCode);

/// <summary>使用独立于业务事务的普通审计存储，允许记录已回滚或拒绝的尝试。</summary>
public interface IOperationAuditStore
{
    /// <summary>持久记录一次操作尝试；普通审计应独立于业务事务，以便保留回滚和拒绝的记录。</summary>
    /// <param name="entry">不含原始请求和响应的操作审计记录。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task RecordAsync(OperationAudit entry, CancellationToken ct);
}

/// <summary>由宿主选定审计范围，默认审计命令，查询可显式开启。</summary>
public interface IAuditSelection
{
    /// <summary>判断给定操作类型是否进入普通审计范围，宿主可据此按业务用途选择命令或查询。</summary>
    /// <param name="operation">用于识别和选择审计范围的操作类型。</param>
    /// <param name="command">是否为命令，假表示查询。</param>
    /// <returns>是否应记录该操作的普通审计。</returns>
    bool Includes(Type operation, bool command);
}

/// <summary>在授权和处理外层记录操作，隔离普通存储失败并输出无敏感数据的警告。</summary>
internal static class Operations
{
    /// <summary>包裹一次调度并记录耗时、结果和普通审计；审计写入失败只告警，业务异常保持原样传播。</summary>
    /// <param name="services">当前宿主或操作作用域的服务容器，用于解析协作服务。</param>
    /// <param name="dispatcher">当前作用域的分发器，作为参数传递以避免逐次创建闭包。</param>
    /// <param name="request">需要分发的命令或查询。</param>
    /// <param name="ct">向业务调用传递的取消信号，普通审计独立完成。</param>
    /// <typeparam name="TRequest">命令或查询的入口契约。</typeparam>
    /// <param name="write">是否为命令写入路径，用于筛选行为和诊断分类。</param>
    /// <param name="run">实际业务调用委托，其异常应按原语义传播。</param>
    /// <param name="stores">已解析的显式审计集合，空值表示在操作结束时从当前作用域取得。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>等待审计结束后交回原业务任务，避免开启诊断时为同步结果创建第二个任务。</returns>
    internal static async ValueTask<Task<T>> RunAsync<TRequest, T>(IServiceProvider services, Dispatcher dispatcher,
        TRequest request, bool write, CancellationToken ct, Func<Dispatcher, TRequest, CancellationToken, ValueTask<Task<T>>> run,
        IEnumerable<IOperationAuditStore>? stores = null)
        where TRequest : notnull
    {
        var operation = request.GetType();
        using var measurement = NexDiagnostics.IsEnabled ? NexDiagnostics.Begin(write ? "command" : "query") : null;
        var clock = services.GetRequiredService<TimeProvider>();
        var current = services.GetRequiredService<ICurrentContext>();
        var started = clock.GetUtcNow();
        var ticks = clock.GetTimestamp();
        // 在业务可能切换上下文之前冻结入口信息，审计保留本次调用最初的身份和目标。
        var actor = current.Actor;
        var tenant = current.Tenant;
        var trace = current.TraceId ?? Activity.Current?.TraceId.ToString();
        Exception? failure = null;
        try
        {
            var operationTask = await run(dispatcher, request, ct);
            // 查询启动后可能仍在等待数据，必须等原任务成功才能计为成功并记录耗时。
            await operationTask;
            measurement?.Succeed();
            return operationTask;
        }
        catch (Exception ex)
        {
            if (ex is CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain })
                measurement?.Unknown();
            failure = ex;
            throw;
        }
        finally
        {
            try
            {
                if (services.GetService<IAuditSelection>()?.Includes(operation, write) ?? write)
                {
                    var (result, code) = Classify(failure);
                    if (result == OperationOutcome.Returned && services.GetService<IUnitOfWorkManager>()?.Current != null)
                        result = OperationOutcome.PendingCommit;
                    var elapsed = clock.GetElapsedTime(ticks);
                    var logger = services.GetService<ILogger<OperationAudit>>();
                    if (logger?.IsEnabled(LogLevel.Information) == true)
                        logger.LogInformation("操作 {Operation} 结果 {Outcome} 错误码 {Code} 追踪 {TraceId}",
                            operation.Name, result, code, trace);
                    // 只在实际存在存储时创建快照，多个接收方共享同一份不可变记录。
                    OperationAudit? entry = null;
                    foreach (var store in stores ?? services.GetServices<IOperationAuditStore>())
                    {
                        entry ??= new OperationAudit(operation.Name, actor, tenant, trace, started.ToUniversalTime(),
                            elapsed, result, code);
                        await store.RecordAsync(entry, CancellationToken.None);
                    }
                }
            }
            catch (Exception)
            {
                try
                {
                    services.GetService<ILogger<OperationAudit>>()?.LogWarning("普通操作审计写入失败，追踪 {TraceId}", trace);
                    Trace.TraceWarning("普通操作审计写入失败。");
                }
                catch (Exception)
                {
                    // 诊断输出异常也不能改变已完成的业务结果。
                }
            }
        }
    }

    /// <summary>把异常映射为稳定审计结果和公开错误码，避免把原始异常内容写入审计记录。</summary>
    /// <param name="failure">待分类或通知的失败信息。</param>
    /// <returns>不包含原始异常内容的操作结果和可公开错误码。</returns>
    private static (OperationOutcome Outcome, string? Code) Classify(Exception? failure) => failure switch
    {
        null => (OperationOutcome.Returned, null),
        OperationCanceledException => (OperationOutcome.Cancelled, "Operation.Cancelled"),
        CommitOutcomeUnknownException => (OperationOutcome.Unknown, "Commit.Unknown"),
        IdempotencyException { Status: ClaimStatus.Uncertain } e => (OperationOutcome.Unknown, e.Code),
        IdempotencyException e => (OperationOutcome.Failed, e.Code),
        UnauthorizedAccessException => (OperationOutcome.Failed, "Access.Denied"),
        DomainException e => (OperationOutcome.Failed, e.Error.Code),
        InputValidationException => (OperationOutcome.Failed, "Input.Invalid"),
        ConcurrencyConflictException => (OperationOutcome.Failed, "Concurrency.Conflict"),
        _ => (OperationOutcome.Failed, "Operation.Failed")
    };
}
