using Microsoft.Extensions.DependencyInjection;

namespace NexDDD.Domain;

/// <summary>故意在领域方法体内访问扩展层，验证私有依赖也能被发现。</summary>
internal static class DomainLeak
{
    internal static Type GetContainerType() => typeof(IServiceCollection);
}
