using NexDDD.Dispatching;
using NexDDD.Repositories;

/// <summary>向查询方返回只读快照，避免公开聚合的内部状态。</summary>
/// <param name="Id">博客标识，和创建命令返回的值一致。</param>
/// <param name="Name">博客显示名称。</param>
/// <param name="Code">博客短码。</param>
internal sealed record BlogDto(Guid Id, string Name, string Code);

/// <summary>根据创建结果读取一篇博客。</summary>
/// <param name="Id">待查询的博客标识。</param>
internal sealed record GetBlogQuery(Guid Id) : IQuery<BlogDto>;

/// <summary>通过只读仓储返回已持久化的博客快照。</summary>
/// <param name="blogs">当前请求作用域的只读仓储。</param>
internal sealed class GetBlogHandler(IReadRepository<Blog, Guid> blogs) : IQueryHandler<GetBlogQuery, BlogDto>
{
    /// <summary>按照标识查询；缺失时由 Web 中间件返回 404。</summary>
    /// <param name="query">包含博客标识的读取请求。</param>
    /// <param name="ct">传递给数据库的取消信号。</param>
    /// <returns>返回只读的博客标识、名称和短码。</returns>
    public async Task<BlogDto> HandleAsync(GetBlogQuery query, CancellationToken ct)
    {
        var blog = await blogs.GetAsync(query.Id, ct);
        return new BlogDto(blog.Id, blog.Name, blog.Code);
    }
}
