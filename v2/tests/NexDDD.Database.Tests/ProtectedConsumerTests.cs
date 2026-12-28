using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Integration;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>在真实消费事务里连续访问同一资源，验证只复用确实取得且仍有效的租约。</summary>
public sealed class ProtectedConsumerTests
{
    /// <summary>首次抢锁失败后再试必须重新获取，事务回滚前不能进入业务。</summary>
    [DatabaseFact]
    public async Task FailedAcquisitionCannotBeReused()
    {
        var probe = new Probe();
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddSingleton<IDistributedLock>(probe);
        services.AddSingleton<IMessageAuthorizer>(probe);
        services.AddNexDDD().AddEntityFrameworkCore<TradingContext>(TestDatabase.Configure)
            .AddConsumer<Notice, Receiver>("test", protectCommands: true)
            .AddHandler<Writer>().AddCommandLock<Write, Policy>();
        await using var host = services.BuildServiceProvider(true);
        host.ValidateNexDDD();
        await using var scope = host.CreateAsyncScope();
        await TestDatabase.CreateSchemaAsync(scope.ServiceProvider.GetRequiredService<TradingContext>());
        var message = new IntegrationEnvelope(Guid.NewGuid(), "notice", 1, DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new Notice()), null, "test", "local", null);
        var result = await host.GetRequiredService<IIntegrationConsumer>().ConsumeAsync("test", message);
        Assert.Equal(ConsumptionResult.RetryableFailure, result);
        Assert.Equal(2, probe.Attempts);
        Assert.Equal(0, probe.Writes);
    }

    /// <summary>仅用于进入受保护消费事务的测试事件。</summary>
    [EventContract("notice", 1)]
    private sealed record Notice : IIntegrationEvent;

    /// <summary>两次请求指向同一资源。</summary>
    private sealed record Write : ICommand<int>;

    /// <summary>为两条命令提供相同的资源及锁租期。</summary>
    private sealed class Policy : ICommandLockPolicy<Write>
    {
        /// <summary>生成固定锁键，使每次申请都遇到相同的资源竞争。</summary>
        public LockRule Describe(Write request) => new("write", "same", TimeSpan.FromSeconds(1));
    }

    /// <summary>授予测试服务身份并记录竞争失败的申请次数，测试不连接外部设备。</summary>
    private sealed class Probe : IDistributedLock, IMessageAuthorizer
    {
        /// <summary>向提供程序实际申请资源锁的次数。</summary>
        internal int Attempts { get; private set; }
        /// <summary>已越过锁保护的业务次数，预期始终为零。</summary>
        internal int Writes { get; set; }

        /// <summary>模拟同一资源始终由其他调用持有，返回空租约。</summary>
        public Task<ILockLease?> TryAcquireAsync(LockRule rule, CancellationToken ct)
        {
            Attempts++;
            return Task.FromResult<ILockLease?>(null);
        }

        /// <summary>为本地测试消息设置不跨租户的服务身份。</summary>
        public ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct) =>
            new(new ConsumerIdentity(new Actor(ActorKind.Service, "local"), default));
    }

    /// <summary>用计数器检出本应被锁拒绝的业务调用。</summary>
    /// <param name="probe">该测试独有的调用记录。</param>
    private sealed class Writer(Probe probe) : ICommandHandler<Write, int>
    {
        /// <summary>将实际业务调用登记到探针并返回次数。</summary>
        public Task<int> HandleAsync(Write request, CancellationToken ct) => Task.FromResult(++probe.Writes);
    }

    /// <summary>捕获第一次明确的冲突后再次请求同一资源，让第二次冲突正常传播。</summary>
    /// <param name="commands">当前消费事务内共享的命令入口。</param>
    private sealed class Receiver(ICommandDispatcher commands) : IIntegrationHandler<Notice>
    {
        /// <summary>在同一事务中触发两次抢锁，取消信号传给两条命令。</summary>
        public async Task HandleAsync(Notice item, IntegrationEnvelope message, CancellationToken ct)
        {
            await Assert.ThrowsAsync<LockUnavailableException>(() => commands.SendAsync(new Write(), ct));
            await commands.SendAsync(new Write(), ct);
        }
    }
}
