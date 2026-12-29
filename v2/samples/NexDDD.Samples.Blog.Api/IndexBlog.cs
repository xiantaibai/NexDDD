using System.Collections.Concurrent;
using NexDDD.DomainEvents;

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
