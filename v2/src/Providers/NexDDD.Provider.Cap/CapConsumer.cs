using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexDDD.Integration;

namespace NexDDD.Provider.Cap;

/// <summary>将未确认结果映射成 CAP 可观察的失败，避免取消异常被组件视为正常返回。</summary>
public sealed class ConsumptionException(ConsumptionResult result) : Exception($"消费未确认，状态为 {result}。")
{
    public ConsumptionResult Result { get; } = result;
}

/// <summary>由订阅端桥接处理状态，并将组件的重试耗尽通知交给独立告警服务。</summary>
public static class CapConsumer
{
    public static async Task ConsumeOrThrowAsync(this IIntegrationConsumer consumer, string group,
        IntegrationEnvelope message, CancellationToken ct = default)
    {
        var status = await consumer.ConsumeAsync(group, message, ct);
        if (status is not (ConsumptionResult.Success or ConsumptionResult.AlreadyProcessed))
            throw new ConsumptionException(status);
    }

    public static void NotifyFailure(FailedInfo failure)
    {
        using var scope = failure.ServiceProvider.CreateScope();
        var item = failure.Message;
        foreach (var sink in scope.ServiceProvider.GetServices<IDeliveryFailureSink>())
        {
            try
            {
                sink.Notify(new DeliveryFailure(item.GetId(), item.GetName(), item.GetGroup(), failure.MessageType.ToString()));
            }
            catch (Exception)
            {
                scope.ServiceProvider.GetService<ILogger<ConsumptionException>>()?.LogError("消费失败通知未送达，已继续通知其他订阅方。");
            }
        }
    }
}
