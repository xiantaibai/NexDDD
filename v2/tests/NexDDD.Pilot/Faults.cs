using System.Collections.Concurrent;

/// <summary>只在隔离子进程中中断实际设备消费。在重启宿主中根据持久事实核实，不凭超时放行。</summary>
internal static class Faults
{
    internal static async Task Child(string point, string marker)
    {
        var observer = new Observer(point);
        using var child = ConsumerHost.Create(services => observer.Register(services));
        await ConsumerHost.InitializeAsync(child);
        await File.WriteAllTextAsync(marker, point);
        await Task.Delay(TimeSpan.FromSeconds(90));
        throw new TimeoutException("未到达指定故障点。");
    }

    internal static async Task<IntegrationEnvelope> Interrupt(string point, Func<Task<IntegrationEnvelope>> publish)
    {
        var marker = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var arg in new[] { typeof(Faults).Assembly.Location, "child", point, marker }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        try
        {
            while (!File.Exists(marker))
            {
                Check(!child.HasExited, "子进程未就绪即退出");
                await Task.Delay(100, timeout.Token);
            }
            var message = await publish();
            await child.WaitForExitAsync(timeout.Token);
            Check(child.ExitCode == (point == "committed" ? 74 : 73), $"子进程退出码 {child.ExitCode}");
            Console.WriteLine($"已中断 {point} 消息 {message.MessageId}");
            return message;
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            File.Delete(marker);
        }
    }

    internal static async Task Recover(IntegrationEnvelope message, VerifiedOutcome decision, List<object> audit)
    {
        var clock = new RecoveryClock();
        using var restarted = ConsumerHost.Create(services => services.AddSingleton<TimeProvider>(clock));
        var consumer = restarted.Services.GetRequiredService<IIntegrationConsumer>();
        await using var scope = restarted.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "delivery"));
        using var tenant = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(message.TenantId!.Value));
        var store = sp.GetProvider<IIdempotencyStore>();
        var key = ConsumptionKey.Create("device", sp.GetRequiredService<IOperationScope>().Key, message);
        var claim = await store.InspectAsync(key, default);
        Check(claim is { Completed: false } && claim.Fingerprint ==
            IdempotencyRule.Digest(message.Topic, message.Data.GetRawText()), "设备占位及指纹");
        clock.After = claim!.Until.AddSeconds(1);
        Check(await consumer.ConsumeAsync("device", message) == ConsumptionResult.UnknownOutcome, "禁止超时重做");
        var facts = await Meter.Facts(message);
        Check(facts == (decision == VerifiedOutcome.Applied ? (1L, 1L) : (0L, 0L)), "恢复依据不足");
        var recovery = (IIdempotencyRecovery)store;
        var retention = TimeSpan.FromDays(7);
        var stale = claim with { Owner = "outdated" };
        Check(!await recovery.ResolveAsync(stale, decision, retention), "拒绝过时快照");
        var evidence = new { message.MessageId, message.TenantId, claim.Key, claim.Owner, claim.Fingerprint,
            claim.Until, reviewer = "pilot-review", decision = decision.ToString(), instructions = facts.Item1,
            receipts = facts.Item2, staleRejected = true };
        var json = JsonSerializer.Serialize(evidence);
        await Meter.Record(json, "核实");
        Check(await recovery.ResolveAsync(claim, decision, retention), "核实应用失败");
        Check(!await recovery.ResolveAsync(claim, decision, retention), "禁止重复核实");
        await Meter.Record(json, "已处理");
        audit.Add(evidence);
        var status = await consumer.ConsumeAsync("device", message);
        Check(status == (decision == VerifiedOutcome.Applied ? ConsumptionResult.AlreadyProcessed : ConsumptionResult.Success),
            "核实后重投 " + status);
    }

    /// <summary>让重启宿主跨过原快照的期限，不篡改持久化占位或系统时钟。</summary>
    private sealed class RecoveryClock : TimeProvider
    {
        public DateTimeOffset? After;
        public override DateTimeOffset GetUtcNow() => After ?? DateTimeOffset.UtcNow;
    }
}

/// <summary>在 CAP 确认前观察实际消费结果，通过调用链上下文辨别指定设备入口。</summary>
internal sealed class Observer(string? fault = null) : IConsumptionBehavior<PaymentNotice>
{
    private readonly AsyncLocal<bool> _device = new();
    private readonly ConcurrentDictionary<Guid, int> _calls = new();
    private readonly ConcurrentDictionary<(Guid, string), TaskCompletionSource<ConsumptionResult>> _results = new();
    public int Errors;

    public void Register(IServiceCollection services)
    {
        var original = services.Single(s => s.ServiceType == typeof(IIntegrationConsumer)).ImplementationType!;
        services.AddSingleton<IIntegrationConsumer>(sp => new Wrapper(
            (IIntegrationConsumer)ActivatorUtilities.CreateInstance(sp, original), this));
        services.AddSingleton<IConsumptionBehavior<PaymentNotice>>(this);
    }

    private TaskCompletionSource<ConsumptionResult> Get(Guid id, string group) =>
        _results.GetOrAdd((id, group), _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    internal async Task Wait(IntegrationEnvelope message, string group, ConsumptionResult? expected = null)
    {
        var status = await Get(message.MessageId, group).Task.WaitAsync(TimeSpan.FromSeconds(40));
        Check(expected == null || expected == status, $"{group} 收到 {status}，预期 {expected}");
    }

    public bool Executed(Guid id) => _calls.ContainsKey(id);

    public Task InvokeAsync(PaymentNotice item, IntegrationEnvelope message, Func<CancellationToken, Task> next, CancellationToken ct)
    {
        if (_device.Value)
        {
            _calls.AddOrUpdate(message.MessageId, 1, (_, n) => n + 1);
            if (fault is "empty" or "applied" && message.TenantId == 1) Environment.Exit(73);
        }
        return next(ct);
    }

    /// <summary>故障子进程暂停报表入口以避开第二个未决占位。正常宿主独立重投并核实报表。</summary>
    private sealed class Wrapper(IIntegrationConsumer inner, Observer probe) : IIntegrationConsumer
    {
        public async Task<ConsumptionResult> ConsumeAsync(string group, IntegrationEnvelope message, CancellationToken ct)
        {
            probe._device.Value = group == "device";
            if (probe.Faulting && group == "report") await Task.Delay(Timeout.Infinite, ct);
            var status = await inner.ConsumeAsync(group, message, ct);
            if (group == "device" && probe.Committing && message.TenantId == 2 && status == ConsumptionResult.Success)
                Environment.Exit(74);
            if (status is ConsumptionResult.Success or ConsumptionResult.AlreadyProcessed)
                probe.Get(message.MessageId, group).TrySetResult(status);
            else Interlocked.Increment(ref probe.Errors);
            return status;
        }
    }

    private bool Faulting => fault != null;
    private bool Committing => fault == "committed";
}
