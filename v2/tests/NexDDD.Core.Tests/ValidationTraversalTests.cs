using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Validation;

namespace NexDDD.Core.Tests;

/// <summary>检查注解验证复用属性元数据时的运行时类型、深度边界和逐次取值。</summary>
public sealed class ValidationTraversalTests
{
    /// <summary>同一验证器处理不同形状的节点，缓存不能保存上次输入的值或错误。</summary>
    /// <returns>重复验证并确认共享节点、空节点、下标、索引器和取消的行为。</returns>
    [Fact]
    public async Task MetadataFollowsRuntimeTypeAndReadsEachObjectAgain()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddValidation();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IInputValidator<object>>();
        var leaf = new Leaf();
        var input = new Branch(new object?[] { null, leaf, new Branch(leaf), 42 });
        var errors = await validator.ValidateAsync(input);
        Assert.Equal(["Child[1].Name", "Child[2].Child.Name"], errors.Select(x => x.Path));
        leaf.Name = "有效";
        Assert.Empty(await validator.ValidateAsync(input));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await validator.ValidateAsync(input, new CancellationToken(true)));
        Assert.Single(await validator.ValidateAsync(new Leaf()));
    }

    /// <summary>带标量属性的末端对象也占用一层，恰好六十四层允许通过，再增加一层应报告完整路径。</summary>
    /// <returns>验证深度错误的路径、类别以及先前有效的边界值。</returns>
    [Fact]
    public async Task LeafCountsTowardsDepthLimit()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddValidation();
        using var host = services.BuildServiceProvider(true);
        using var scope = host.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IInputValidator<object>>();
        object input = new Leaf { Name = "有效" };
        for (var i = 0; i < 63; i++)
            input = new Branch(input);
        Assert.Empty(await validator.ValidateAsync(input));
        var failure = await Assert.ThrowsAsync<InputValidationException>(async () =>
            await validator.ValidateAsync(new Branch(input)));
        var error = Assert.Single(failure.Errors);
        Assert.Equal("Validation.MaxDepth", error.Code);
        Assert.Equal(string.Join(".", Enumerable.Repeat("Child", 64)), error.Path);
    }

    /// <summary>声明为对象的子节点可在运行时指向集合、叶节点或其他分支。</summary>
    /// <param name="Child">需要继续验证的实际子节点。</param>
    private sealed record Branch(object Child);

    /// <summary>可重复赋值的末端节点，索引器不参与递归取值。</summary>
    private sealed class Leaf
    {
        /// <summary>同一实例的必填值可在两次验证之间变化。</summary>
        [Required] public string? Name { get; set; }

        /// <summary>验证器无法提供索引，误读时立即失败。</summary>
        /// <param name="index">测试用的索引位置。</param>
        public object this[int index] => throw new InvalidOperationException("不应读取索引器。");
    }
}
