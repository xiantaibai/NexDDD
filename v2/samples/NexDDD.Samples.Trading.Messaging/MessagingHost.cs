using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using DotNetCore.CAP;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexDDD.DependencyInjection;
using NexDDD.DomainEvents;
using NexDDD.Integration;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Provider.Cap;
using NexDDD.Provider.Cap.PostgreSql;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using Npgsql;

namespace NexDDD.Samples.Trading.Messaging;

/// <summary>为信封、订阅和队列就绪检查集中维护稳定的路由标识。</summary>
public static class PaymentRoutes
{
    public const string Name = "account.posted";
    public const int Version = 1;
    public const string Topic = Name + ".v1";
    public const string Device = "device";
    public const string Report = "report";
    public const string Verification = "verification";
}

/// <summary>显式定义对外到账通知，支付号与消息号承担不同的去重职责。</summary>
[EventContract(PaymentRoutes.Name, PaymentRoutes.Version)]
public sealed record PaymentNotice(string PaymentNo, long AccountId, decimal Amount, bool Debit,
    string Channel = "P", string Merchant = "M") : IIntegrationEvent;

/// <summary>在原始业务时刻创建跨服务快照，内部事件仍留在本地。</summary>
public sealed class NotifyPosting(IIntegrationPublisher publisher) : IDomainEventHandler<Posted>
{
    public async Task HandleAsync(Posted item, CancellationToken ct) =>
        await publisher.PublishAsync(new PaymentNotice(item.PaymentNo, item.AccountId, item.Amount, item.Debit, item.Channel, item.Merchant),
            item.OccurredAt, correlationId: item.PaymentNo, ct: ct);
}

/// <summary>仅使用本机隔离服务组合可选可靠发布，业务项目本身无需引用 CAP 和 RabbitMQ。</summary>
public static class MessagingHost
{
    public static async Task WaitForQueuesAsync(params string[] names)
    {
        var factory = new RabbitMQ.Client.ConnectionFactory
        {
            HostName = "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_AMQP_PORT")!),
            UserName = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_USER")!,
            Password = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_PASS")!
        };
        await using var connection = await factory.CreateConnectionAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        foreach (var name in names)
        {
            while (true)
            {
                await using var channel = await connection.CreateChannelAsync(cancellationToken: timeout.Token);
                try
                {
                    var queue = await channel.QueueDeclarePassiveAsync(name, timeout.Token);
                    if (queue.ConsumerCount > 0) break;
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
                {
                    // 队列尚未建好，等待消费组完成绑定。
                }
                await Task.Delay(100, timeout.Token);
            }
        }
    }

    public static string Connection
    {
        get
        {
            if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
                throw new InvalidOperationException("请使用 eng/with-messaging.sh 分配隔离服务。");
            return new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
                Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
                Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
            }.ConnectionString;
        }
    }

    /// <summary>创建按账户排队并在记账事务中写入通知的示例宿主。</summary>
    /// <param name="extra">在基础注册后追加的测试服务。</param>
    /// <param name="fault">可选的数据库故障拦截器。</param>
    /// <param name="interrupt">是否模拟提交确认中断。</param>
    /// <param name="adapter">是否启用消息与业务同事务适配。</param>
    /// <param name="exchange">可选的隔离消息交换机名称。</param>
    /// <returns>由调用者启动和释放的宿主，缺少隔离资源配置时抛出异常。</returns>
    public static IHost Create(Action<INexDddBuilder>? extra = null, IInterceptor? fault = null,
        bool interrupt = false, bool adapter = true, string? exchange = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        var services = builder.Services;
        services.AddSingleton<Deliveries>();
        services.AddTransient<DeliveryProbe>();
        services.AddCap(options =>
        {
            // 事务提交后交给 CAP 并行发送。发件箱持久登记和 RabbitMQ 确认仍然保留。
            options.EnablePublishParallelSend = true;
            options.UsePostgreSql(Connection);
            options.UseRabbitMQ(rabbit =>
            {
                rabbit.HostName = "127.0.0.1";
                rabbit.Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_AMQP_PORT")!);
                rabbit.UserName = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_USER")!;
                rabbit.Password = Environment.GetEnvironmentVariable("RABBITMQ_DEFAULT_PASS")!;
                rabbit.PublishConfirms = true;
                if (exchange != null) rabbit.ExchangeName = exchange;
            });
            options.FailedRetryInterval = 2;
            options.FallbackWindowLookbackSeconds = 1;
            // 并行发送会在一次断线期间连续尝试多次，给恢复后的发件箱扫描保留重试机会。
            options.FailedRetryCount = 32;
        });
        var nex = services.AddTrading(o =>
        {
            o.UseNpgsql(Connection);
            if (fault != null) o.AddInterceptors(fault);
            if (interrupt) o.AddInterceptors(new StopAfterCommit());
        }).UsePostgreSqlClaimInsert()
          .AddCommandQueue<PostPayment>(static command => command.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture))
          .AddIntegrationEvents("trading", requireTransaction: adapter).AddCapTransport().AddHandler<NotifyPosting>();
        if (adapter) nex.AddCapPostgresTransaction();
        extra?.Invoke(nex);
        var host = builder.Build();
        host.Services.ValidateNexDDD();
        return host;
    }

    /// <summary>在测试子进程内于数据库确认提交和内存投递之间中断，留给重启后的 CAP 恢复。</summary>
    private sealed class StopAfterCommit : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            if (data.Context is TradingContext context && context.ChangeTracker.Entries<Ledger>().Any())
                Environment.Exit(72);
            return Task.CompletedTask;
        }
    }
}

/// <summary>通过本地等待句柄观察真实投递，仅保留最近一千零二十四个已完成信封。持久核实使用业务表。</summary>
public sealed class Deliveries
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IntegrationEnvelope>> _received = new();
    private readonly Queue<string> _completed = new();

    /// <summary>使同一付款号的投递和等待方共享一个完成信号。</summary>
    /// <param name="key">要观察的付款号。</param>
    /// <returns>等待方的续体异步执行，避免阻塞消费线程。</returns>
    private TaskCompletionSource<IntegrationEnvelope> Get(string key) =>
        _received.GetOrAdd(key, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>仅在首次投递时记录完成顺序，淘汰历史信封时不干扰仍在等待的付款号。</summary>
    /// <param name="item">可反序列化为交易通知的实际信封，格式错误交给 CAP 处理。</param>
    internal void Accept(IntegrationEnvelope item)
    {
        var number = item.Data.Deserialize<PaymentNotice>()!.PaymentNo;
        if (!Get(number).TrySetResult(item)) return;
        lock (_completed)
        {
            _completed.Enqueue(number);
            if (_completed.Count > 1024) _received.TryRemove(_completed.Dequeue(), out _);
        }
    }

    /// <summary>仅供演示使用，等待当前窗口内的一笔投递。</summary>
    /// <param name="paymentNo">本次观察的付款号。</param>
    /// <returns>收到的信封，四十秒内没有观察到投递则抛出超时异常。</returns>
    public Task<IntegrationEnvelope> NextAsync(string paymentNo) => Get(paymentNo).Task.WaitAsync(TimeSpan.FromSeconds(40));
}

/// <summary>独立观察组验证 CAP 与 RabbitMQ 实际投递的消息内容。</summary>
public sealed class DeliveryProbe(Deliveries deliveries) : ICapSubscribe
{
    [CapSubscribe(PaymentRoutes.Topic, Group = PaymentRoutes.Verification)]
    public void Receive(IntegrationEnvelope message) => deliveries.Accept(message);
}
