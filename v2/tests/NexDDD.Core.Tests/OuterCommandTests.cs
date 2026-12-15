using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Locking;

namespace NexDDD.Core.Tests;

/// <summary>在没有事务管理器、外层也未声明策略时，仍只允许最外层命令应用去重和锁。</summary>
public sealed class OuterCommandTests
{
    [Fact]
    public async Task InnerPolicyCannotStartIndependentExecution()
    {
        var services = new ServiceCollection();
        services.AddNexDDD().AddHandler<Handler>().AddIdempotencyPolicy<Child, Policy>().AddCommandLock<Child, Policy>();
        await using var host = services.BuildServiceProvider();
        var commands = host.GetRequiredService<IDispatcher>();
        Assert.Equal(5, await commands.SendAsync(new Parent()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => commands.SendAsync(new Child()));
    }

    /// <summary>代表没有任何幂等或锁策略的外部请求。</summary>
    private sealed record Parent : ICommand<int>;

    /// <summary>代表仅单独调用时需要独占执行的内部命令。</summary>
    private sealed record Child : ICommand<int>;

    /// <summary>检测嵌套执行错误进入任一策略的情况。</summary>
    private sealed class Policy : IIdempotencyPolicy<Child>, ICommandLockPolicy<Child>
    {
        public IdempotencyRule Describe(Child request) => throw new InvalidOperationException("已检查去重策略。");
        LockRule ICommandLockPolicy<Child>.Describe(Child request) => throw new InvalidOperationException("已检查锁策略。");
    }

    /// <summary>依次执行外层和内层，返回可确认成功执行的结果。</summary>
    private sealed class Handler(IDispatcher commands) : ICommandHandler<Parent, int>, ICommandHandler<Child, int>
    {
        public Task<int> HandleAsync(Parent request, CancellationToken ct) => commands.SendAsync(new Child(), ct);
        public Task<int> HandleAsync(Child request, CancellationToken ct) => Task.FromResult(5);
    }
}
