namespace NexDDD.Identity;

/// <summary>供应用在构造实体之前获取标识，具体生成策略由宿主选择。</summary>
public interface IIdGenerator<TId> where TId : notnull
{
    ValueTask<TId> NextAsync(CancellationToken ct = default);
}

/// <summary>通过运行时生成 Guid，允许应用不配置外部标识服务。</summary>
public sealed class GuidGenerator : IIdGenerator<Guid>
{
    public ValueTask<Guid> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Guid.NewGuid());
    }
}
