namespace NexDDD.DomainEvents;

/// <summary>控制领域事件订阅者同步发命令时的诊断和拒绝策略，不改变事务归属。</summary>
public enum EventCommandDetection
{
    /// <summary>允许调用且不记录嵌套风险，仍检查深度和数量。</summary>
    Off,
    /// <summary>允许执行并用类型名报告调用路径，不记录业务参数。</summary>
    Warn,
    /// <summary>在进入子命令管线之前拒绝，并否决当前工作单元。</summary>
    Throw
}

/// <summary>约束当前宿主的同步命令与事件调用链，配置不影响其他容器。</summary>
public sealed class DomainEventCommandOptions
{
    /// <summary>默认 Warn。Off 只关闭可选告警，Throw 在事件中禁止发送命令。</summary>
    public EventCommandDetection Detection { get; set; } = EventCommandDetection.Warn;

    /// <summary>默认关闭。开启后为每个领域事件订阅者生成追踪阶段，类型名只进入追踪，不作为指标维度。</summary>
    public bool TraceHandlers { get; set; }

    /// <summary>命令和事件各自允许的同时在栈层数，首层计一，默认 8，允许 1 至 64。超过时即使关闭检测也拒绝。</summary>
    public int MaxDepth { get; set; } = 8;

    /// <summary>一次根命令或独立事件中允许从事件处理器发起的命令总数，默认 64，必须大于零。超出时拒绝。</summary>
    public int MaxCommandsPerRoot { get; set; } = 64;
}
