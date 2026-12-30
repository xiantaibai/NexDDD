using System.Collections.Concurrent;

/// <summary>记录真实 CAP 入口的每次尝试，按业务键、消费组和投递号分别等待结果。</summary>
internal sealed class DeliveryLog
{
    private readonly ConcurrentDictionary<(long, string, string), TaskCompletionSource<IntegrationEnvelope>> _first = new();
    private readonly ConcurrentDictionary<(Guid, string), int> _success = new();
    private readonly ConcurrentDictionary<(long, string, string), int> _calls = new();
    internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Retries, Unknown, Errors;
    internal void Register(IServiceCollection services)
    {
        var original = services.Single(s => s.ServiceType == typeof(IIntegrationConsumer)).ImplementationType!;
        services.AddSingleton<IIntegrationConsumer>(sp => new Tap(
            (IIntegrationConsumer)ActivatorUtilities.CreateInstance(sp, original), this));
    }

    private TaskCompletionSource<IntegrationEnvelope> First(long tenant, string number, string group) =>
        _first.GetOrAdd((tenant, number, group), _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    internal Task<IntegrationEnvelope> Wait(long tenant, string number, string group) =>
        First(tenant, number, group).Task.WaitAsync(TimeSpan.FromSeconds(60));

    internal int Count(long tenant, string number, string group) => _calls.GetValueOrDefault((tenant, number, group));

    /// <summary>在长测逐笔核对两个消费组之后释放观察状态，保留全程失败和重试计数。</summary>
    /// <param name="message">已核实设备回执和报表的交易通知。</param>
    internal void Forget(IntegrationEnvelope message)
    {
        foreach (var group in new[] { PaymentRoutes.Device, PaymentRoutes.Report })
        {
            var key = (message.TenantId!.Value, message.CorrelationId!, group);
            _first.TryRemove(key, out _);
            _calls.TryRemove(key, out _);
            _success.TryRemove((message.MessageId, group), out _);
        }
    }

    internal async Task Replay(Payments pay, IntegrationEnvelope message)
    {
        int Processed(string group) => _success.GetValueOrDefault((message.MessageId, group));
        var device = Processed("device");
        var report = Processed("report");
        await pay.Publish(message);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (Processed("device") <= device || Processed("report") <= report)
            await Task.Delay(20, deadline.Token);
    }

    /// <summary>只在跨租户测试中暂停设备入口，报表继续使用原消费管线。</summary>
    private sealed class Tap(IIntegrationConsumer inner, DeliveryLog log) : IIntegrationConsumer
    {
        public async Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct)
        {
            var tenant = message.TenantId!.Value;
            var number = message.CorrelationId!;
            log._calls.AddOrUpdate((tenant, number, group), 1, (_, count) => count + 1);
            if (group == "device" && number == "parallel")
            {
                log.Paused.TrySetResult();
                await log.Resume.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
            }
            var status = await inner.ConsumeAsync(group, message, ct);
            if (status is ConsumptionResult.Success or ConsumptionResult.AlreadyProcessed)
            {
                log._success.AddOrUpdate((message.MessageId, group), 1, (_, count) => count + 1);
                log.First(tenant, number, group).TrySetResult(message);
            }
            else if (status == ConsumptionResult.RetryableFailure) Interlocked.Increment(ref log.Retries);
            else if (status == ConsumptionResult.UnknownOutcome) Interlocked.Increment(ref log.Unknown);
            else Interlocked.Increment(ref log.Errors);
            return status;
        }
    }
}
