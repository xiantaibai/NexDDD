using Microsoft.Extensions.DependencyInjection;
using NexDDD.Authorization;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;

namespace NexDDD.Core.Tests;

/// <summary>验证脱离 Web 的直接调用也必须通过每个声明的功能权限。</summary>
public sealed class PermissionTests
{
    [Fact]
    public async Task QueryAndCommandFailClosedWithoutChecker()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<ProtectedHandler>();
        using (var missing = services.BuildServiceProvider())
        {
            var dispatcher = missing.GetRequiredService<IDispatcher>();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.QueryAsync(new Report()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatcher.SendAsync(new ActionRequest()));
        }
        services.AddScoped<IPermissionChecker, ReadOnly>();
        using var host = services.BuildServiceProvider();
        var allowed = host.GetRequiredService<IDispatcher>();
        Assert.Equal(42, await allowed.QueryAsync(new Report()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => allowed.SendAsync(new ActionRequest()));
    }

    /// <summary>声明读取报表所必需的功能权限。</summary>
    [RequirePermission("read")]
    private sealed record Report : IQuery<int>;

    /// <summary>要求同时具备查询与变更权限。</summary>
    [RequirePermission("read"), RequirePermission("write")]
    private sealed record ActionRequest : ICommand<int>;

    /// <summary>只提供查询权限，用于确认多项声明必须全部满足。</summary>
    private sealed class ReadOnly : IPermissionChecker
    {
        public ValueTask<bool> AllowsAsync(string permission, CancellationToken ct) => ValueTask.FromResult(permission == "read");
    }

    /// <summary>为命令与查询提供相同结果，便于单独验证权限检查。</summary>
    private sealed class ProtectedHandler : IQueryHandler<Report, int>, ICommandHandler<ActionRequest, int>
    {
        public Task<int> HandleAsync(Report request, CancellationToken ct) => Task.FromResult(42);
        public Task<int> HandleAsync(ActionRequest request, CancellationToken ct) => Task.FromResult(42);
    }
}
