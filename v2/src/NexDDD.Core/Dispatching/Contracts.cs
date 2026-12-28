using NexDDD.DomainEvents;

namespace NexDDD.Dispatching;

/// <summary>描述写入意图及其业务返回值。</summary>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface ICommand<TResult>;

/// <summary>供无返回命令在通用管线中表示执行完成。</summary>
public readonly record struct Unit;

/// <summary>表示调用方只需等待执行完成的命令。</summary>
public interface ICommand : ICommand<Unit>;

/// <summary>声明只读请求的结果类型。</summary>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface IQuery<TResult>;

/// <summary>编排一个写用例，业务数据由处理器直接返回。</summary>
/// <typeparam name="TCommand">需要处理的命令类型。</typeparam>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface ICommandHandler<TCommand, TResult> where TCommand : ICommand<TResult>
{
    /// <summary>执行业务命令并返回业务结果，最终保存和提交由外层工作单元协调。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>命令的业务结果，返回本身不代表外层事务已经提交。</returns>
    Task<TResult> HandleAsync(TCommand command, CancellationToken ct);
}

/// <summary>将无返回命令接入相同的写管线。</summary>
/// <typeparam name="TCommand">需要处理的命令类型。</typeparam>
public interface ICommandHandler<TCommand> : ICommandHandler<TCommand, Unit> where TCommand : ICommand
{
    /// <summary>执行无返回值的业务命令，最终保存和提交仍由外层工作单元协调。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>命令的业务结果，返回本身不代表外层事务已经提交。</returns>
    new Task HandleAsync(TCommand command, CancellationToken ct);

    /// <summary>将无返回命令适配到通用结果管线，等待处理完成后返回空结果标记。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示无返回命令已经处理完成的空结果标记。</returns>
    async Task<Unit> ICommandHandler<TCommand, Unit>.HandleAsync(TCommand command, CancellationToken ct)
    {
        await HandleAsync(command, ct);
        return default;
    }
}

/// <summary>处理只读请求并直接返回投影结果。</summary>
/// <typeparam name="TQuery">需要处理的查询类型。</typeparam>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface IQueryHandler<TQuery, TResult> where TQuery : IQuery<TResult>
{
    /// <summary>执行只读用例并返回查询结果，通常投影为调用方所需的数据结构。</summary>
    /// <param name="query">表达只读意图的查询。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前只读用例生成的查询结果。</returns>
    Task<TResult> HandleAsync(TQuery query, CancellationToken ct);
}

/// <summary>允许逐层等待嵌套命令。同一作用域的独立并行写入会被拒绝，请为每条并行调用链建立独立作用域。</summary>
public interface ICommandDispatcher
{
    /// <summary>将命令送入当前作用域的处理管线；嵌套调用共享外层工作单元，返回时不代表外层事务已经提交。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>命令处理结果；嵌套调用仍须等待外层工作单元最终提交。</returns>
    Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default);
    /// <summary>将命令送入当前作用域的处理管线；嵌套调用共享外层工作单元，返回时不代表外层事务已经提交。</summary>
    /// <param name="command">表达业务变更意图的命令。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>命令处理结果；嵌套调用仍须等待外层工作单元最终提交。</returns>
    Task SendAsync(ICommand command, CancellationToken ct = default);
}

/// <summary>只暴露按类型分发查询的能力。</summary>
public interface IQueryDispatcher
{
    /// <summary>分发查询并返回处理器结果，执行查询适用的授权与管线行为。</summary>
    /// <param name="query">表达只读意图的查询。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">本次调度返回的业务结果类型。</typeparam>
    /// <returns>完成授权及查询管线后的只读结果。</returns>
    Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default);
}

/// <summary>为需要多类调度能力的调用方共享当前作用域。</summary>
public interface IDispatcher : ICommandDispatcher, IQueryDispatcher, IDomainEventDispatcher;

/// <summary>按注册顺序包裹处理器，允许提前返回或向下传递取消信号。</summary>
/// <typeparam name="TRequest">管线处理的请求类型。</typeparam>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface IBehavior<TRequest, TResult>
{
    /// <summary>包裹下一步处理，可提前返回或调用下一步；向下传递取消信号并遵循所属操作的事务边界。</summary>
    /// <param name="request">待处理的业务请求。</param>
    /// <param name="next">后续管线及处理器的调用委托，应传入有效的取消信号。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前行为提前返回的结果，或后续管线的处理结果。</returns>
    Task<TResult> InvokeAsync(TRequest request, Func<CancellationToken, Task<TResult>> next, CancellationToken ct);
}

/// <summary>仅应用于写入请求的管线扩展。</summary>
/// <typeparam name="TCommand">需要处理的命令类型。</typeparam>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface ICommandBehavior<TCommand, TResult> : IBehavior<TCommand, TResult> where TCommand : ICommand<TResult>;

/// <summary>仅应用于查询请求的管线扩展。</summary>
/// <typeparam name="TQuery">需要处理的查询类型。</typeparam>
/// <typeparam name="TResult">业务处理返回的结果类型。</typeparam>
public interface IQueryBehavior<TQuery, TResult> : IBehavior<TQuery, TResult> where TQuery : IQuery<TResult>;
