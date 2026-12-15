using System.Collections.Concurrent;
using NexDDD.Repositories;
using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Identity;

namespace NexDDD.Samples.Basic.Products;

/// <summary>封装创建商品时的名称与明细。</summary>
internal sealed record CreateProduct([property: Required] string Name, Detail[] Items) : ICommand<Guid>;

/// <summary>声明需要逐项验证的输入数量。</summary>
internal sealed record Detail([property: Range(1, 1000)] int Amount);

/// <summary>按应用层预分配的标识读取商品。</summary>
internal sealed record GetProduct(Guid Id) : IQuery<string>;

/// <summary>用内存字典保留一个示例宿主中的商品及事件处理记录。</summary>
internal sealed class Catalog
{
    public ConcurrentDictionary<Guid, Product> Products { get; } = new();
    public ConcurrentQueue<Guid> Indexed { get; } = new();
}

/// <summary>由应用分配标识，保存内存对象并交给当前事件队列。</summary>
internal sealed class CreateHandler(IIdGenerator<Guid> ids, Catalog catalog, DomainEventQueue events)
    : ICommandHandler<CreateProduct, Guid>
{
    public async Task<Guid> HandleAsync(CreateProduct command, CancellationToken ct)
    {
        var product = new Product(await ids.NextAsync(ct), command.Name);
        if (!catalog.Products.TryAdd(product.Id, product)) throw new InvalidOperationException("商品标识冲突。");
        events.Track(product);
        return product.Id;
    }
}

/// <summary>读取示例存储中的名称投影。</summary>
internal sealed class GetHandler(Catalog catalog) : IQueryHandler<GetProduct, string>
{
    public Task<string> HandleAsync(GetProduct query, CancellationToken ct) =>
        Task.FromResult(catalog.Products.TryGetValue(query.Id, out var product) ? product.Name : throw new EntityNotFoundException());
}

/// <summary>表示商品已进入本地索引。</summary>
internal sealed record ProductIndexed(Guid Id) : IDomainEvent;

/// <summary>响应创建事实并触发下一轮本地索引通知。</summary>
internal sealed class IndexHandler(DomainEventQueue events, Catalog catalog)
    : IDomainEventHandler<ProductCreated>, IDomainEventHandler<ProductIndexed>
{
    public Task HandleAsync(ProductCreated item, CancellationToken ct)
    {
        events.Enqueue(new ProductIndexed(item.Id));
        return Task.CompletedTask;
    }

    public Task HandleAsync(ProductIndexed item, CancellationToken ct)
    {
        catalog.Indexed.Enqueue(item.Id);
        return Task.CompletedTask;
    }
}
