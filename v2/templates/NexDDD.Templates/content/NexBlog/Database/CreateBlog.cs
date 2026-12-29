using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.Identity;
using NexDDD.Repositories;
#if (idempotency)
using NexDDD.Idempotency;
#endif

/// <summary>接收博客名称与短码，启用去重时由调用方为一次业务操作提供稳定的请求号。</summary>
/// <param name="Name">必填的博客名称。</param>
/// <param name="Code">唯一短码，使用小写英文、数字与连字符。</param>
#if (idempotency)
/// <param name="RequestId">同一请求的重试必须复用原请求号。</param>
#endif
internal sealed record CreateBlogCommand(
#if (idempotency)
    [property: Required, MaxLength(64)] string RequestId,
#endif
    [property: Required, MaxLength(80)] string Name,
    [property: Required, RegularExpression("[a-z][a-z0-9-]{2,29}")] string Code
) : ICommand<Guid>;

/// <summary>创建聚合并交给当前工作单元，唯一性由数据库最终判定。</summary>
/// <param name="ids">创建聚合前分配稳定标识。</param>
/// <param name="blogs">与工作单元使用同一上下文的写仓储。</param>
internal sealed class CreateBlogHandler(IIdGenerator<Guid> ids, IRepository<Blog, Guid> blogs)
    : ICommandHandler<CreateBlogCommand, Guid>
{
    /// <summary>登记新增对象，事件发现、写入与提交由框架负责。</summary>
    /// <param name="command">通过输入验证的请求。</param>
    /// <param name="ct">业务及数据库操作的取消信号。</param>
    /// <returns>博客标识，保留字及重复短码由入口转换成业务错误。</returns>
    public async Task<Guid> HandleAsync(CreateBlogCommand command, CancellationToken ct)
    {
        var blog = Blog.Create(await ids.NextAsync(ct), command.Name, command.Code);
        await blogs.AddAsync(blog, ct);
        return blog.Id;
    }
}
#if (idempotency)

/// <summary>将请求号和输入指纹关联，区分重复提交与同号异参。</summary>
internal sealed class BlogPolicy : IIdempotencyPolicy<CreateBlogCommand>
{
    /// <summary>以业务操作和请求号标识一次写入，在同一事务内记录完成状态。</summary>
    /// <param name="command">包含非空请求号和内容的已验证命令。</param>
    /// <returns>使用数据库默认保留期的去重规则。</returns>
    public IdempotencyRule Describe(CreateBlogCommand command) =>
        new("blog.create", command.RequestId, IdempotencyRule.Digest(command.Name.Trim(), command.Code));
}
#endif
