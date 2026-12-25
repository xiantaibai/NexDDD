namespace NexDDD.Identity;

/// <summary>供应用在构造实体之前获取标识，具体生成策略由宿主选择。</summary>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IIdGenerator<TId> where TId : notnull
{
    /// <summary>生成供应用构造实体使用的下一个标识，允许提供程序通过取消信号停止外部生成操作。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>供应用显式传入实体构造函数的新标识。</returns>
    ValueTask<TId> NextAsync(CancellationToken ct = default);
}

/// <summary>通过运行时生成 Guid，允许应用不配置外部标识服务。</summary>
public sealed class GuidGenerator : IIdGenerator<Guid>
{
    /// <summary>检查取消状态后使用运行时生成 Guid，不访问外部标识服务。</summary>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>由运行时新生成的 Guid。</returns>
    public ValueTask<Guid> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Guid.NewGuid());
    }
}
