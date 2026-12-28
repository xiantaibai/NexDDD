using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Auditing;
using NexDDD.DomainEvents;
using NexDDD.UnitOfWork;

namespace NexDDD.Dispatching;

/// <summary>按容器记录可选服务的注册信息，不解析或持有任何作用域对象。</summary>
/// <param name="catalog">容器的注册目录，不提供目录时沿用完整解析路径。</param>
/// <param name="policy">当前容器显式配置的事件命令检测参数，省略时采用默认策略。</param>
internal sealed class DispatchFeatures(IServiceProviderIsService? catalog = null, EventCommandPolicy? policy = null)
{
    /// <summary>在根容器中保存不可变的检测策略，运行状态由各作用域独立维护。</summary>
    internal EventCommandPolicy Policy { get; } = policy ?? new(new DomainEventCommandOptions());

    /// <summary>存在事务管理器时必须逐次读取当前工作单元。</summary>
    internal bool HasUnitOfWork { get; } = catalog?.IsService(typeof(IUnitOfWorkManager)) ?? true;

    /// <summary>宿主提供选择器时，即使是查询也需逐次判断审计范围。</summary>
    internal bool HasSelection { get; } = catalog?.IsService(typeof(IAuditSelection)) ?? true;

    /// <summary>普通命令的审计信息是否可能被日志或存储接收。</summary>
    internal bool HasAudit { get; } = catalog is null || catalog.IsService(typeof(ILogger<OperationAudit>)) ||
        catalog.IsService(typeof(IOperationAuditStore));
}
