using NexDDD.DomainEvents;

namespace NexDDD.Dispatching;

/// <summary>描述写入意图及其业务返回值。</summary>
public interface ICommand<TResult>;

/// <summary>供无返回命令在通用管线中表示执行完成。</summary>
public readonly record struct Unit;

/// <summary>表示调用方只需等待执行完成的命令。</summary>
public interface ICommand : ICommand<Unit>;

/// <summary>声明只读请求的结果类型。</summary>
public interface IQuery<TResult>;

/// <summary>编排一个写用例，业务数据由处理器直接返回。</summary>
public interface ICommandHandler<TCommand, TResult> where TCommand : ICommand<TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken ct);
}

/// <summary>将无返回命令接入相同的写管线。</summary>
public interface ICommandHandler<TCommand> : ICommandHandler<TCommand, Unit> where TCommand : ICommand
{
    new Task HandleAsync(TCommand command, CancellationToken ct);

    async Task<Unit> ICommandHandler<TCommand, Unit>.HandleAsync(TCommand command, CancellationToken ct)
    {
        await HandleAsync(command, ct);
        return default;
    }
}

/// <summary>处理只读请求并直接返回投影结果。</summary>
public interface IQueryHandler<TQuery, TResult> where TQuery : IQuery<TResult>
{
    Task<TResult> HandleAsync(TQuery query, CancellationToken ct);
}

/// <summary>提供独立的写入口，允许命令在当前作用域内嵌套执行。</summary>
public interface ICommandDispatcher
{
    Task<T> SendAsync<T>(ICommand<T> command, CancellationToken ct = default);
    Task SendAsync(ICommand command, CancellationToken ct = default);
}

/// <summary>只暴露按类型分发查询的能力。</summary>
public interface IQueryDispatcher
{
    Task<T> QueryAsync<T>(IQuery<T> query, CancellationToken ct = default);
}

/// <summary>为需要多类调度能力的调用方共享当前作用域。</summary>
public interface IDispatcher : ICommandDispatcher, IQueryDispatcher, IDomainEventDispatcher;

/// <summary>按注册顺序包裹处理器，允许提前返回或向下传递取消信号。</summary>
public interface IBehavior<TRequest, TResult>
{
    Task<TResult> InvokeAsync(TRequest request, Func<CancellationToken, Task<TResult>> next, CancellationToken ct);
}

/// <summary>仅应用于写入请求的管线扩展。</summary>
public interface ICommandBehavior<TCommand, TResult> : IBehavior<TCommand, TResult> where TCommand : ICommand<TResult>;

/// <summary>仅应用于查询请求的管线扩展。</summary>
public interface IQueryBehavior<TQuery, TResult> : IBehavior<TQuery, TResult> where TQuery : IQuery<TResult>;
