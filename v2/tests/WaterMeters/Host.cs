global using System.Diagnostics;
global using System.Text.Json;
global using Microsoft.EntityFrameworkCore;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Hosting;
global using NexDDD.Context;
global using NexDDD.DependencyInjection;
global using NexDDD.Dispatching;
global using NexDDD.Idempotency;
global using NexDDD.Integration;
global using NexDDD.Repositories;
global using Npgsql;
global using static Lab;
using System.Linq.Expressions;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NexDDD.Locking;
using NexDDD.Provider.Cap;
using NexDDD.Provider.Cap.PostgreSql;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Provider.Redis;
using StackExchange.Redis;

/// <summary>水电表库，固定支付、指令和报表的租户内唯一性。</summary>
sealed class MeterDb(DbContextOptions<MeterDb> options, ICurrentContext current) : TenantDbContext(options, current)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<MeterAccount>().Property(x => x.Merchant).IsConcurrencyToken();
        model.Entity<Posting>().Property(x => x.Merchant).IsConcurrencyToken();
        model.Entity<Posting>().HasIndex(x => new { x.TenantId, x.Payment }).IsUnique().HasDatabaseName("payment_unique");
        model.Entity<Projection>().HasIndex(x => new { x.TenantId, x.Payment, x.Kind }).IsUnique();
        model.ConfigureNexDDD(this).ConfigureDatabaseIdempotency();
    }
}

/// <summary>合成服务身份只允许进入已知租户。撤权影响新请求，受限对账只看到商户 A。</summary>
sealed class Access(ICurrentContext current) : ITenantAccess, IDataRule<MeterAccount>, IDataRule<Posting>, IMessageAuthorizer
{
    internal static bool Revoked { get; set; }
    public bool CanEnter(Actor actor, TenantScope scope) => actor.Kind == ActorKind.Service &&
        scope.Id is 11 or 22 && (actor.Id is "auditor" or "restricted" or "delivery" ||
        (actor.Id == "cashier" && !(scope.Id == 11 && Revoked)));
    Expression<Func<MeterAccount, bool>> IDataRule<MeterAccount>.Read =>
        a => current.Actor.Id != "restricted" || a.Merchant == "A";
    Expression<Func<Posting, bool>> IDataRule<Posting>.Read =>
        a => current.Actor.Id != "restricted" || a.Merchant == "A";
    Expression<Func<MeterAccount, bool>> IDataRule<MeterAccount>.Write => a => current.Actor.Id == "cashier";
    Expression<Func<Posting, bool>> IDataRule<Posting>.Write => a => current.Actor.Id == "cashier";
    public ValueTask<ConsumerIdentity> VerifyAsync(string group, IntegrationEnvelope message, CancellationToken ct)
    {
        if (message.Source != "meters" || message.TenantId is not (11 or 22) || group is not ("device" or "report"))
            throw new UnauthorizedAccessException();
        return ValueTask.FromResult(new ConsumerIdentity(new Actor(ActorKind.Service, "delivery"),
            TenantScope.For(message.TenantId.Value)));
    }
}

/// <summary>仅在本机临时容器中组合 PostgreSQL、CAP、RabbitMQ 与消费锁。</summary>
static class Lab
{
    internal static readonly AsyncLocal<List<string>?> Commands = new();
    internal static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException(key);
    internal static string Connection => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = int.Parse(Env("NEXDDD_TEST_PORT")), Username = "postgres",
        Password = Env("NEXDDD_TEST_PASSWORD"), Database = "nexddd_test"
    }.ConnectionString;

    internal static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("核对失败 " + reason);
    }

    internal static IHost Create(IInterceptor? observer = null, bool subscribe = true, int capWorker = 1)
    {
        Check(Env("NEXDDD_ENGINE") == "postgres" && Env("NEXDDD_PILOT") == "1", "隔离环境");
        var host = Host.CreateApplicationBuilder();
        host.Logging.ClearProviders();
        host.Services.AddScoped<IDataRule<MeterAccount>, Access>().AddScoped<IDataRule<Posting>, Access>()
            .AddScoped<Statement>().AddScoped<History>()
            .AddScoped<ICompletedResult<Charge, decimal>, History>();
        host.Services.AddCap(o =>
        {
            o.UsePostgreSql(Connection);
            o.UseRabbitMQ(r =>
            {
                r.HostName = "127.0.0.1";
                r.Port = int.Parse(Env("NEXDDD_AMQP_PORT"));
                r.UserName = Env("RABBITMQ_DEFAULT_USER");
                r.Password = Env("RABBITMQ_DEFAULT_PASS");
                r.ExchangeName = "water.tests";
                r.PublishConfirms = true;
            });
            o.FailedRetryInterval = 3;
            o.FallbackWindowLookbackSeconds = 5;
            o.FailedRetryCount = 5;
        });
        // 同机多进程可能由相同网卡推导出同一个 CAP 节点号。仅在隔离试点按角色分配。
        host.Services.AddSingleton<ISnowflakeId>(new SnowflakeId(capWorker));
        var nex = host.Services.AddNexDDD().AddMultiTenancy<Access>((_, _) => Connection)
            .AddHandler<Credit>().AddEntityFrameworkCore<MeterDb>(options =>
            {
                options.UseNpgsql(Connection).LogTo(line => Commands.Value?.Add(line), [RelationalEventId.CommandExecuted]);
                if (observer != null) options.AddInterceptors(observer);
            })
            .AddDatabaseIdempotency().AddIdempotencyPolicy<Charge, PaymentKey>()
            .AddIntegrationEvents("meters", requireTransaction: true).AddCapTransport().AddCapPostgresTransaction();
        if (subscribe)
        {
            host.Services.AddScoped<IMessageAuthorizer, Access>();
            host.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(new ConfigurationOptions
            {
                EndPoints = { { "127.0.0.1", int.Parse(Env("NEXDDD_REDIS_PORT")) } },
                Password = Env("NEXDDD_REDIS_PASSWORD")
            }));
            nex.AddHandler<SaveInstruction>().AddCommandLock<Issue, DeviceKey>().AddRedisLock()
                .AddCapRoutes<Routes>()
                .AddConsumer<Credited, Device>("device", deduplicate: true, protectCommands: true)
                .AddConsumer<Credited, Report>("report", deduplicate: true);
        }
        var result = host.Build();
        result.Services.ValidateNexDDD();
        return result;
    }

    internal static async Task Start(IHost host)
    {
        await host.StartAsync();
        var broker = new RabbitMQ.Client.ConnectionFactory
        {
            HostName = "127.0.0.1", Port = int.Parse(Env("NEXDDD_AMQP_PORT")),
            UserName = Env("RABBITMQ_DEFAULT_USER"), Password = Env("RABBITMQ_DEFAULT_PASS")
        };
        await using var link = await broker.CreateConnectionAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        foreach (string queue in new[] { "device.v1", "report.v1" })
        {
            while (true)
            {
                await using var channel = await link.CreateChannelAsync(cancellationToken: deadline.Token);
                try
                {
                    if ((await channel.QueueDeclarePassiveAsync(queue, deadline.Token)).ConsumerCount != 0) break;
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == 404) { }
                await Task.Delay(100, deadline.Token);
            }
        }
    }
}
