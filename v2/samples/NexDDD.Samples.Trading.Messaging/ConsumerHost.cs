using DotNetCore.CAP;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Integration;
using NexDDD.Locking;
using NexDDD.Provider.Cap;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Provider.Redis;
using NexDDD.Validation;
using Npgsql;
using StackExchange.Redis;

namespace NexDDD.Samples.Trading.Messaging;

/// <summary>把消息组、消费者事务库和资源锁组合到单独宿主，使用独立测试交换机。</summary>
public static class ConsumerHost
{
    /// <summary>从本机隔离库连接派生独立消费库，使用相同的临时端口和凭据。</summary>
    public static string Connection => new NpgsqlConnectionStringBuilder(MessagingHost.Connection)
        { Database = "nexddd_consumers" }.ConnectionString;

    /// <summary>组装独立的消费宿主，允许测试附加服务或故障拦截器。调用方负责启动和释放宿主。</summary>
    /// <param name="configure">可选的附加服务配置。</param>
    /// <param name="fault">用于模拟消费事务失败的数据库拦截器。</param>
    /// <returns>启用数据库幂等的消费宿主，缺少隔离资源配置时抛出异常。</returns>
    public static IHost Create(Action<IServiceCollection>? configure = null, IInterceptor? fault = null)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", int.Parse(Environment.GetEnvironmentVariable("NEXDDD_REDIS_PORT")!) } },
            Password = Environment.GetEnvironmentVariable("NEXDDD_REDIS_PASSWORD")
        }));
        // 固定数量的分区限制键空间。同一账户在进入消费事务前排队，碰撞只会使两个账户串行。
        services.AddSingleton(_ => PartitionedRateLimiter.Create<int, int>(lane =>
            RateLimitPartition.GetConcurrencyLimiter(lane, static _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 1, QueueLimit = 16, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            })));
        services.AddCap(options =>
        {
            options.ConsumerThreadCount = 4;
            options.UsePostgreSql(Connection);
            options.UseRabbitMQ(rabbit =>
            {
                rabbit.HostName = "127.0.0.1";
                rabbit.Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_AMQP_PORT")!);
                rabbit.UserName = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_USER")!;
                rabbit.Password = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_PASS")!;
                rabbit.ExchangeName = "nexddd.consumers";
                rabbit.PublishConfirms = true;
            });
            options.FailedRetryInterval = 2;
            options.FallbackWindowLookbackSeconds = 2;
            options.FailedRetryCount = 4;
            options.FailedThresholdCallback = CapConsumer.NotifyFailure;
        });
        services.AddScoped<IMessageAuthorizer, Access>();
        services.AddScoped<ICompletedResult<CreateInstruction, Guid>, ExistingInstruction>();
        services.AddNexDDD().AddMultiTenancy<Access>((tenant, source) =>
                tenant.Id is 1 or 2 && source == "delivery" ? Connection : null)
            .AddValidation().AddHandler<CreateHandler>()
            .AddEntityFrameworkCore<ConsumerDb>((sp, o) =>
            {
                o.UseNpgsql(sp.GetRequiredService<IConnectionStringResolver>().Resolve("delivery"));
                if (fault != null) o.AddInterceptors(fault);
            })
            .AddDatabaseIdempotency().UsePostgreSqlClaimInsert()
            .AddIdempotencyPolicy<CreateInstruction, InstructionPolicy>()
            .AddCommandLock<CreateInstruction, InstructionPolicy>().AddRedisLock()
            .AddCapTransport().AddCapRoutes<Routes>()
            .AddConsumer<PaymentNotice, DeviceHandler>(PaymentRoutes.Device,
                new ConsumerOptions { Deduplicate = true, ProtectCommands = true })
            .AddConsumer<PaymentNotice, ReportHandler>(PaymentRoutes.Report, new ConsumerOptions { Deduplicate = true });
        configure?.Invoke(services);
        var host = builder.Build();
        host.Services.ValidateNexDDD();
        return host;
    }

    /// <summary>以授权服务身份建消费表并等待队列就绪，失败时让调用方中止投递。</summary>
    public static async Task InitializeAsync(IHost host)
    {
        await using var entry = host.Services.CreateAsyncScope();
        var sp = entry.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
        await sp.GetRequiredService<ITenantScope>().RunAsync(TenantScope.For(1), async (scope, ct) =>
            await scope.GetRequiredService<ConsumerDb>().Database.EnsureCreatedAsync(ct));
        await host.StartAsync();
        await MessagingHost.WaitForQueuesAsync(PaymentRoutes.Device + ".v1", PaymentRoutes.Report + ".v1");
    }

    /// <summary>示例信任专用交换机中的交易发布方，逐个核对消费组与授权租户。</summary>
    private sealed class Access : IMessageAuthorizer, ITenantAccess
    {
        /// <summary>核对来源、消费组和租户，只为可信信封创建服务身份，拒绝越权投递。</summary>
        public ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct)
        {
            if (message.Source != "trading" || group is not (PaymentRoutes.Device or PaymentRoutes.Report) || message.TenantId is not (1 or 2))
                throw new UnauthorizedAccessException();
            return ValueTask.FromResult(new ConsumerIdentity(new Actor(ActorKind.Service, "delivery"),
                TenantScope.For(message.TenantId.Value)));
        }

        /// <summary>限制投递服务只能进入示例预置的两个租户。</summary>
        public bool CanEnter(Actor actor, TenantScope target) => actor == new Actor(ActorKind.Service, "delivery")
            && target.Id is 1 or 2;
    }

    /// <summary>CAP 只解析无业务依赖的路由，处理器由消费管线在可信范围内创建。</summary>
    /// <param name="consumer">在授权和幂等保护下分发消息的框架入口。</param>
    /// <param name="lanes">由消费宿主管理的有界设备通道，等待时不占用业务连接。</param>
    public sealed class Routes(IIntegrationConsumer consumer, PartitionedRateLimiter<int> lanes) : ICapSubscribe
    {
        /// <summary>向设备消费组交付消息，取消及失败交由 CAP 处理。</summary>
        /// <param name="message">仅使用租户号和账户号选择通道，实际授权仍由消费管线负责。</param>
        /// <param name="ct">在等待和执行期间生效的取消信号。</param>
        /// <returns>业务事务和租约清理完成后返回，通道满时抛出忙异常供消息重试。</returns>
        [CapSubscribe(PaymentRoutes.Topic, Group = PaymentRoutes.Device)]
        public async Task Device(IntegrationEnvelope message, CancellationToken ct)
        {
            var account = message.Data.ValueKind == JsonValueKind.Object &&
                message.Data.TryGetProperty(nameof(PaymentNotice.AccountId), out var field) &&
                field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var id) ? id : 0;
            var lane = HashCode.Combine(message.TenantId, account) & 255;
            using var permit = await lanes.AcquireAsync(lane, 1, ct);
            if (!permit.IsAcquired) throw new LockUnavailableException();
            await consumer.ConsumeOrThrowAsync(PaymentRoutes.Device, message, ct);
        }

        /// <summary>向报表消费组交付消息，失败时保留重试信号。</summary>
        /// <param name="message">由报表组独立核对的消息。</param>
        /// <param name="ct">当前投递的取消信号。</param>
        /// <returns>报表处理完成后返回，失败交给 CAP。</returns>
        [CapSubscribe(PaymentRoutes.Topic, Group = PaymentRoutes.Report)]
        public Task Report(IntegrationEnvelope message, CancellationToken ct) =>
            consumer.ConsumeOrThrowAsync(PaymentRoutes.Report, message, ct);
    }
}
