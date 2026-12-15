using NexDDD.Diagnostics;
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
public enum OperationOutcome { Returned, PendingCommit, Failed, Cancelled, Unknown }

/// <summary>记录操作的最小元数据，不保存请求、响应、原始异常和领域参数。</summary>
public sealed record OperationAudit(string Operation, Actor Actor, TenantScope Tenant, string? TraceId,
    DateTimeOffset StartedAt, TimeSpan Duration, OperationOutcome Outcome, string? ErrorCode);

/// <summary>使用独立于业务事务的普通审计存储，允许记录已回滚或拒绝的尝试。</summary>
public interface IOperationAuditStore
{
    Task RecordAsync(OperationAudit entry, CancellationToken ct);
}

/// <summary>由宿主选定审计范围，默认审计命令，查询可显式开启。</summary>
public interface IAuditSelection
{
    bool Includes(Type operation, bool command);
}

/// <summary>在授权和处理外层记录操作，隔离普通存储失败并输出无敏感数据的警告。</summary>
internal static class Operations
{
    internal static async Task<T> RunAsync<T>(IServiceProvider services, Type operation, bool write, Func<Task<T>> run)
    {
        using var measurement = NexDiagnostics.Begin(write ? "command" : "query");
        var clock = services.GetRequiredService<TimeProvider>();
        var current = services.GetRequiredService<ICurrentContext>();
        var started = clock.GetUtcNow();
        var ticks = clock.GetTimestamp();
        var actor = current.Actor;
        var tenant = current.Tenant;
        var trace = current.TraceId ?? Activity.Current?.TraceId.ToString();
        Exception? failure = null;
        try
        {
            var value = await run();
            measurement.Succeed();
            return value;
        }
        catch (Exception ex)
        {
            if (ex is CommitOutcomeUnknownException or IdempotencyException { Status: ClaimStatus.Uncertain })
                measurement.Unknown();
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
                    var entry = new OperationAudit(operation.Name, actor, tenant, trace, started.ToUniversalTime(),
                        clock.GetElapsedTime(ticks), result, code);
                    services.GetService<ILogger<OperationAudit>>()?.LogInformation(
                        "操作 {Operation} 结果 {Outcome} 错误码 {Code} 追踪 {TraceId}", entry.Operation, result, code, trace);
                    foreach (var store in services.GetServices<IOperationAuditStore>())
                        await store.RecordAsync(entry, CancellationToken.None);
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
