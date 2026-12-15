using System.ComponentModel.DataAnnotations;
using NexDDD.Dispatching;
using NexDDD.Identity;
using NexDDD.Repositories;

namespace NexStarter.Products;

/// <summary>接收符合长度约束的商品名称并返回新标识。</summary>
internal sealed record CreateProduct([property: Required, MaxLength(100)] string Name) : ICommand<Guid>;

/// <summary>根据应用已分配的标识请求商品名称。</summary>
internal sealed record ProductName(Guid Id) : IQuery<string>;

/// <summary>在当前作用域演示命令与查询的协作，示例存储只保留到作用域结束。</summary>
internal sealed class Catalog(IIdGenerator<Guid> ids, Dictionary<Guid, string> products)
    : ICommandHandler<CreateProduct, Guid>, IQueryHandler<ProductName, string>
{
    public async Task<Guid> HandleAsync(CreateProduct request, CancellationToken ct)
    {
        var id = await ids.NextAsync(ct);
        products.Add(id, request.Name.Trim());
        return id;
    }

    public Task<string> HandleAsync(ProductName request, CancellationToken ct) =>
        Task.FromResult(products.TryGetValue(request.Id, out var name) ? name : throw new EntityNotFoundException());
}
