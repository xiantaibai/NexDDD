using NexDDD.Domain;

namespace NexDDD.Samples.Basic.Products;

/// <summary>记录创建商品时已经确定的标识和名称。</summary>
internal sealed record ProductCreated(Guid Id, string Name) : IDomainEvent;

/// <summary>维护商品名称规则，在首次保存前记录商品创建事实。</summary>
internal sealed class Product : AggregateRoot<Guid>
{
    private static readonly ErrorDefinition MissingName = new("Products.MissingName", "商品名称不能为空。");

    public Product(Guid id, string name) : base(id)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException(MissingName);

        Name = name.Trim();
        Raise(new ProductCreated(id, Name));
    }

    public string Name { get; }
}
