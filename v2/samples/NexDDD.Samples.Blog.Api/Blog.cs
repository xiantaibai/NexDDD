using NexDDD.Domain;

/// <summary>记录创建时已确定的博客信息，使订阅者无需重新查询聚合。</summary>
/// <param name="Id">应用分配的博客标识。</param>
/// <param name="Name">去除首尾空格的名称。</param>
/// <param name="Code">通过保留字检查的短码。</param>
internal sealed record BlogCreated(Guid Id, string Name, string Code) : IDomainEvent;

/// <summary>维护博客创建规则，区分首次创建和从持久化数据恢复的对象。</summary>
internal sealed class Blog : AggregateRoot<Guid>
{
    /// <summary>初始化已有状态，读取旧数据时不会重复产生创建事件。</summary>
    /// <param name="id">应用分配的标识。</param>
    /// <param name="name">保存的博客名称。</param>
    /// <param name="code">保存的博客短码。</param>
    private Blog(Guid id, string name, string code) : base(id)
        => (Name, Code) = (name, code);

    /// <summary>对外展示的博客名称。</summary>
    public string Name { get; private set; }

    /// <summary>用户选择的博客短码。</summary>
    public string Code { get; private set; }

    /// <summary>校验名称和短码，禁止使用管理入口的保留字，成功后暂存创建事件。</summary>
    /// <param name="id">本次创建使用的新标识。</param>
    /// <param name="name">用户填写的名称。</param>
    /// <param name="code">用户选择的短码。</param>
    /// <returns>新博客。空名称、空短码或保留字会引发领域异常。</returns>
    public static Blog Create(Guid id, string name, string code)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
            throw new DomainException(new ErrorDefinition("Blog.MissingFields", "名称和短码不能为空。"));
        if (code.Trim().Equals("admin", StringComparison.OrdinalIgnoreCase))
            throw new DomainException(new ErrorDefinition("Blog.ReservedCode", "该短码已保留。"));

        var blog = new Blog(id, name.Trim(), code.Trim());
        blog.Raise(new BlogCreated(id, blog.Name, blog.Code));
        return blog;
    }
}
