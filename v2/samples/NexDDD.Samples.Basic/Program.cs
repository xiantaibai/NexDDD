using NexDDD.Identity;
using NexDDD.Samples.Basic.Products;

var id = await new GuidGenerator().NextAsync();
var product = new Product(id, "水表");
var products = new Dictionary<Guid, Product> { [id] = product };
var created = (ProductCreated)product.TakeEvents().Single();
Console.WriteLine($"已创建商品 {created.Id}，查询结果为{products[created.Id].Name}。");
