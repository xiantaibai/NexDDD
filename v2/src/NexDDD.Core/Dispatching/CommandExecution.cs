using NexDDD.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.DomainEvents;

namespace NexDDD.Dispatching;

/// <summary>独占当前作用域的写入和事件分发。每次异步调用只允许当前链顶继续向下嵌套。</summary>
/// <param name="features">所在容器的深度限制与事件命令检测配置。</param>
internal class CommandExecution(DispatchFeatures features)
{
    /// <summary>由本作用域的分发器和命令边界共享的容器级元数据，不含请求及作用域服务。</summary>
    private protected DispatchFeatures Features { get; } = features;

    // 令牌只标识调用链，不携带作用域、请求或业务对象。异步方法返回后运行时会恢复调用方的执行上下文。
    private static readonly AsyncLocal<object?> Flow = new();
    private object? _owner;
    private int _depth;
    private int _eventDepth;
    private int _eventCommands;
    private Type? _root;
    private Type? _event;
    private Type? _handler;

    /// <summary>由外层事务的所有者显式开启独立业务命令的保护，真正的嵌套命令仍复用父命令保护。</summary>
    internal bool ProtectCommands { get; set; }

    /// <summary>已有命令时不可另起重算。</summary>
    internal bool ExecutingCommand => _depth > 0;

    /// <summary>内层命令复用已有保护，不单独启用幂等或加锁。</summary>
    internal bool Nested => _depth > 1;

    /// <summary>独立事件也可能发起当前首条命令，此时必须执行命令检测和数量检查。</summary>
    internal bool InEvent => _eventDepth > 0;

    /// <summary>取得独占执行权。必须由异步分发入口直接调用，冲突时不接触原调用的事务和事件队列。</summary>
    /// <param name="publish">只在无回调的空事件检查中为假，该路径无需向子调用传递执行权。</param>
    /// <returns>本次独占令牌与退出后需要恢复的父令牌。</returns>
    internal (object Token, object? Parent) Enter(bool publish = true)
    {
        var parent = Volatile.Read(ref _owner);
        // 有用户回调时必须逐次创建新令牌，旧任务可能仍持有之前捕获的上下文。
        // 空事件没有用户回调，使用从不写入逻辑上下文的占位对象，仍要竞争同一独占权。
        object token = publish ? new object() : this;
        if (parent != null && Flow.Value != parent ||
            Interlocked.CompareExchange(ref _owner, token, parent) != parent)
            throw NexDiagnostics.Failure("NEX1004", "同一作用域已有写入或事件分发。请逐条 await，独立并行操作请各自创建作用域。");
        if (publish) Flow.Value = token;
        return (token, parent);
    }

    /// <summary>在事件清理或事务结束后恢复上一层，避免释放仍在执行的其他调用。</summary>
    /// <param name="frame">进入时取得的两个令牌，不依赖回调结束时的环境值。</param>
    internal void Leave((object Token, object? Parent) frame)
    {
        if (Interlocked.CompareExchange(ref _owner, frame.Parent, frame.Token) != frame.Token)
            throw NexDiagnostics.Failure("NEX1004", "子命令尚未结束。请等待每个子命令完成后再退出当前处理器。");
    }

    /// <summary>登记根命令类型并记录当前实际执行层次。</summary>
    /// <param name="type">即将执行的命令类型。</param>
    /// <returns>首次进入命令时为真。</returns>
    internal bool BeginCommand(Type type)
    {
        if (++_depth != 1) return false;
        _root = type;
        return true;
    }

    /// <summary>在业务执行前检查深度和事件调用策略，超限时向外层报告失败。</summary>
    /// <param name="command">命令类型，不读取请求载荷。</param>
    /// <param name="services">当前作用域，仅在需要告警时解析日志。</param>
    internal void CheckCommand(Type command, IServiceProvider services)
    {
        if (_depth > Features.Policy.MaxDepth)
            throw new InvalidOperationException($"命令 {command.Name} 超过最大深度 {Features.Policy.MaxDepth}。");
        if (_handler is null) return;
        var policy = Features.Policy;
        if (++_eventCommands > policy.MaxCommandsPerRoot)
            throw new InvalidOperationException($"事件命令超过 {policy.MaxCommandsPerRoot} 条，请检查 {_handler!.Name}。");
        if (policy.Detection == EventCommandDetection.Off)
            return;

        var path = $"{_root?.Name} → {_event!.Name} → {_handler!.Name} → {command.Name}";
        if (policy.Detection == EventCommandDetection.Throw)
            throw new InvalidOperationException($"NEX_EVENT_COMMAND 已拒绝 {path}。请在外层编排，跨事务工作使用可靠集成事件。");
        try
        {
            services.GetService<ILogger<Dispatcher>>()?.LogWarning(
                "NEX_EVENT_COMMAND 事件内发送命令 {Path}，请检查共享事务的加锁顺序，命令深度 {Depth}", path, _depth);
        }
        catch (Exception)
        {
            // 日志组件故障不应使已允许的业务变成回滚。
        }
    }

    /// <summary>撤销当前命令登记，根命令结束后复位计数。</summary>
    internal void EndCommand()
    {
        if (--_depth != 0) return;
        _root = null;
        if (_eventDepth == 0) _eventCommands = 0;
    }

    /// <summary>登记事件类型，进入前检查递归限制并保存父事件现场。</summary>
    /// <param name="type">待分发的事件类型。</param>
    /// <returns>父事件与订阅者，用于处理完成后恢复调用路径。</returns>
    internal (Type?, Type?) BeginEvent(Type type)
    {
        if (_eventDepth >= Features.Policy.MaxDepth)
            throw new InvalidOperationException($"领域事件 {type.Name} 超过最大深度 {Features.Policy.MaxDepth}。");
        var previous = (_event, _handler);
        _eventDepth++;
        _event = type;
        _handler = null;
        return previous;
    }

    /// <summary>登记当前订阅者，以便诊断后续命令的调用来源。</summary>
    /// <param name="handler">将被调用的订阅者类型。</param>
    /// <returns>当前根命令的类型，独立事件没有根命令。</returns>
    internal Type? SelectHandler(Type handler)
    {
        _handler = handler;
        return _root;
    }

    /// <summary>恢复父事件的诊断现场，最外层独立事件退出时复位命令数量。</summary>
    /// <param name="previous">进入前保存的事件与订阅者。</param>
    internal void EndEvent((Type?, Type?) previous)
    {
        (_event, _handler) = previous;
        if (--_eventDepth == 0 && _depth == 0) _eventCommands = 0;
    }
}
