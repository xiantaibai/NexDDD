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
    /// <returns>原业务调用的返回值，审计写入失败不替换该结果。</returns>
    internal static async Task<T> RunAsync<TRequest, T>(IServiceProvider services, Dispatcher dispatcher,
        TRequest request, bool write, CancellationToken ct, Func<Dispatcher, TRequest, CancellationToken, Task<T>> run,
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
            var value = await run(dispatcher, request, ct);
            measurement?.Succeed();
            return value;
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
