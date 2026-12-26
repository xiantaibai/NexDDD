using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Identity;

/// <summary>接收创建博客所需的输入，标识由应用分配。</summary>
/// <param name="Name">必填的博客名称，最多八十个字符。</param>
/// <param name="Code">以小写字母开头的三到三十位短码，可使用小写字母、数字和连字符。</param>
internal sealed record CreateBlogCommand(
    [property: Required, MaxLength(80)] string Name,
    [property: Required, RegularExpression("[a-z][a-z0-9-]{2,29}")] string Code
) : ICommand<Guid>;

/// <summary>创建博客聚合，并把它登记为本次命令的领域事件来源。</summary>
/// <param name="ids">在领域对象创建前分配标识的服务。</param>
/// <param name="events">当前作用域的事件队列，随外层命令排空。</param>
internal sealed class CreateBlogHandler(IIdGenerator<Guid> ids, DomainEventQueue events)
    : ICommandHandler<CreateBlogCommand, Guid>
{
    /// <summary>把已验证的输入交给聚合，领域规则不满足时不会登记事件来源。</summary>
    /// <param name="command">包含名称和短码的创建请求。</param>
    /// <param name="ct">传给标识生成器的取消信号。</param>
    /// <returns>用于随后查询的博客标识，外层分发器还会等待事件处理完成。</returns>
    public async Task<Guid> HandleAsync(CreateBlogCommand command, CancellationToken ct)
    {
        var blog = Blog.Create(await ids.NextAsync(ct), command.Name, command.Code);
        events.Track(blog);
        return blog.Id;
    }
}
