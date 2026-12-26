using System.Collections.Concurrent;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Repositories;

/// <summary>向查询方返回只读快照，避免公开聚合的内部状态。</summary>
/// <param name="Id">博客标识，和创建命令返回的值一致。</param>
/// <param name="Name">博客显示名称。</param>
/// <param name="Code">博客短码。</param>
internal sealed record BlogDto(Guid Id, string Name, string Code);

/// <summary>根据创建结果读取一篇博客。</summary>
/// <param name="Id">待查询的博客标识。</param>
internal sealed record GetBlogQuery(Guid Id) : IQuery<BlogDto>;

/// <summary>在本地事件处理期间生成读模型，供后续请求查询。</summary>
/// <param name="index">本机演示进程内共享的博客快照。</param>
internal sealed class IndexBlog(ConcurrentDictionary<Guid, BlogDto> index)
    : IDomainEventHandler<BlogCreated>
{
    /// <summary>按标识写入事件携带的快照，重复收到相同事件时覆盖同一条记录。</summary>
    /// <param name="item">博客创建时记录的事实。</param>
    /// <param name="ct">写入快照前检查的取消信号。</param>
    /// <returns>本地快照更新完成的任务。</returns>
    public Task HandleAsync(BlogCreated item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        index[item.Id] = new BlogDto(item.Id, item.Name, item.Code);
        return Task.CompletedTask;
    }
}

/// <summary>只读取事件生成的快照，不修改博客或产生新事件。</summary>
/// <param name="index">与事件订阅者共用的内存快照。</param>
internal sealed class GetBlogHandler(ConcurrentDictionary<Guid, BlogDto> index)
    : IQueryHandler<GetBlogQuery, BlogDto>
{
    /// <summary>按标识查找博客，找不到时由 Web 中间件将异常转换为 404。</summary>
    /// <param name="query">携带目标标识的查询。</param>
    /// <param name="ct">读取前检查的取消信号。</param>
    /// <returns>命中时返回只读快照，否则抛出资源不存在异常。</returns>
    public Task<BlogDto> HandleAsync(GetBlogQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(index.TryGetValue(query.Id, out var blog)
            ? blog : throw new EntityNotFoundException());
    }
}
