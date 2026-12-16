using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;

namespace NexDDD.Core.Tests;

/// <summary>验证解析冲突、身份转换以及并发操作上下文的隔离和撤销。</summary>
public sealed class ContextTests
{
    [Fact]
    public void DuplicateTenantSetupCannotMixAccessAndConnectionPolicies()
    {
        var builder = new ServiceCollection().AddNexDDD().AddMultiTenancy<Grant>((_, _) => "original");
        Assert.Throws<InvalidOperationException>(() => builder.AddMultiTenancy<Grant>((_, _) => "replacement"));
    }

    [Fact]
    public async Task AuthorizeCandidatesAndInvalidateEscapedScope()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddMultiTenancy<Grant>((_, _) => null);
        services.AddSingleton<ITenantResolver>(new Target(TenantScope.Host));
        services.AddSingleton<ITenantResolver>(new Target(TenantScope.For(8)));
        await using var root = services.BuildServiceProvider(true);
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var current = sp.GetRequiredService<ICurrentContext>();
        var entry = sp.GetRequiredService<IActorScope>();
        var tenant = sp.GetRequiredService<ITenantScope>();
        Assert.Throws<InvalidOperationException>(() => current.GetId<long>());
        using (entry.Enter(new Actor(ActorKind.User, "a")))
            Assert.Throws<FormatException>(() => current.GetId<long>());
        Assert.Throws<UnauthorizedAccessException>(() => tenant.Resolve());
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Actor> late;
        using (entry.Enter(new Actor(ActorKind.System, "job")))
        {
            late = Task.Run(async () => { await done.Task; return current.Actor; });
            using var host = tenant.Change(TenantScope.Host);
            await Task.WhenAll(Enumerable.Range(1, 12).Select(id =>
                tenant.RunAsync(TenantScope.For(id), async (_, _) =>
                {
                    await Task.Yield();
                    Assert.Equal(id, current.RequireId());
                })));
            Assert.Equal(TenantScope.Host, current.Tenant);
        }
        done.SetResult();
        Assert.Equal(Actor.Anonymous, await late);
        Assert.Equal(TenantKind.Unresolved, current.Tenant.Kind);
    }

    /// <summary>从给定入口返回测试候选目标。</summary>
    private sealed record Target(TenantScope Tenant) : ITenantResolver
    {
        public TenantScope? Resolve() => Tenant;
    }

    /// <summary>只允许已知的结算任务切换平台及各租户范围。</summary>
    private sealed class Grant : ITenantAccess
    {
        public bool CanEnter(Actor actor, TenantScope target) => actor == new Actor(ActorKind.System, "job");
    }
}
