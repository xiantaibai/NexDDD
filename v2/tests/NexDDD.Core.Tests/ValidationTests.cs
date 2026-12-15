using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Validation;

namespace NexDDD.Core.Tests;

/// <summary>验证命令及查询共用的异步验证和嵌套路径。</summary>
public sealed class ValidationTests
{
    [Fact]
    public async Task ReportsEveryPathWithoutFollowingCyclesOrExecutingHandlers()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddValidation().AddHandler<Handler>();
        services.AddScoped<IInputValidator<Input>, ExtraRule>();
        using var host = services.BuildServiceProvider();
        var dispatch = host.GetRequiredService<IDispatcher>();
        var item = new Node();
        item.Parent = item;
        var request = new Input([item, item], DateTimeOffset.UtcNow);
        var command = await Assert.ThrowsAsync<InputValidationException>(() => dispatch.SendAsync(request));
        var query = await Assert.ThrowsAsync<InputValidationException>(() => dispatch.QueryAsync(request));
        foreach (var ex in new[] { command, query })
        {
            Assert.Equal(["Items[0].Name", "Items[1].Name", "Items"], ex.Errors.Select(e => e.Path));
            Assert.Equal("Input.Duplicate", ex.Errors.Last().Code);
        }
    }

    /// <summary>在两种入口提交同一份数据。</summary>
    private sealed record Input(Node[] Items, DateTimeOffset At) : ICommand<int>, IQuery<int>;

    /// <summary>带有反向引用和必填字段的输入明细。</summary>
    private sealed class Node
    {
        [Required] public string? Name { get; set; }
        public Node? Parent { get; set; }
    }

    /// <summary>异步报告重复提交的对象引用。</summary>
    private sealed class ExtraRule : IInputValidator<Input>
    {
        public async ValueTask<IReadOnlyList<InputError>> ValidateAsync(Input input, CancellationToken ct)
        {
            await Task.Yield();
            return input.Items.Distinct().Count() == input.Items.Length ? [] : [new("Items", "Input.Duplicate")];
        }
    }

    /// <summary>检测验证失败后误入处理器的情况。</summary>
    private sealed class Handler : ICommandHandler<Input, int>, IQueryHandler<Input, int>
    {
        public Task<int> HandleAsync(Input command, CancellationToken ct) => throw new InvalidOperationException();
    }
}
