using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;
using NexDDD.Validation;

namespace NexDDD.Integration;

/// <summary>启动时拒绝同组同主题重复入口，允许不同版本和消费组各自独立处理。</summary>
public static class ConsumptionExtensions
{
    /// <summary>按组和事件契约登记强类型订阅，选择事务、消费去重及内层命令保护，重复路由或能力冲突立即报错。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="transactional">是否在工作单元内完成消费，默认启用。</param>
    /// <param name="deduplicate">是否使用本消费组独立的消息去重，默认关闭。</param>
    /// <param name="protectCommands">是否允许消费事务中的内部命令启用业务幂等和锁，默认关闭且要求事务模式。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <typeparam name="THandler">处理当前集成事件的具体订阅者类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
        => builder.AddConsumer<T, THandler>(group, new ConsumerOptions(), transactional, deduplicate, protectCommands);

    /// <summary>按组和事件契约登记强类型订阅，选择事务、消费去重及内层命令保护，重复路由或能力冲突立即报错。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="options">本订阅的保护开关和幂等窗口。非默认开关应集中在选项或兼容参数中的一处设置。</param>
    /// <param name="transactional">是否在工作单元内完成消费，默认启用。</param>
    /// <param name="deduplicate">是否使用本消费组独立的消息去重，默认关闭。</param>
    /// <param name="protectCommands">是否允许消费事务中的内部命令启用业务幂等和锁，默认关闭且要求事务模式。</param>
    /// <typeparam name="T">具有固定名称和版本的集成事件类型。</typeparam>
    /// <typeparam name="THandler">处理当前集成事件的具体订阅者类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddConsumer<T, THandler>(this INexDddBuilder builder, string group,
        ConsumerOptions options, bool transactional = true, bool deduplicate = false, bool protectCommands = false)
        where T : IIntegrationEvent where THandler : class, IIntegrationHandler<T>
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Transactional || options.Deduplicate || options.ProtectCommands)
        {
            if (!transactional || deduplicate || protectCommands)
                throw new ArgumentException("请在 ConsumerOptions 或兼容布尔参数中选择一处设置消费开关。", nameof(options));
            (transactional, deduplicate, protectCommands) = (options.Transactional, options.Deduplicate, options.ProtectCommands);
        }
        if (options.ProcessingTimeout <= TimeSpan.Zero || options.CompletedRetention <= TimeSpan.Zero ||
            options.ProcessingTimeout > TimeSpan.FromDays(3650) || options.CompletedRetention > TimeSpan.FromDays(3650))
            throw new ArgumentOutOfRangeException(nameof(options), "消费处理期限和完成保留期必须大于零且不超过 3650 天。");
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        var topic = EventContractAttribute.For<T>().Topic;
        var services = builder.Services;
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService || descriptor.ImplementationInstance is not ConsumerRoute route || route.Topic != topic)
                continue;
            if (route.EventType != typeof(T))
                throw new InvalidOperationException($"主题 {topic} 已绑定 {route.EventType.Name}，请为 {typeof(T).Name} 选择独立版本。");
            if (route.Group == group)
                throw new InvalidOperationException($"消费组 {group} 已绑定 {topic}，请移除重复注册。");
        }
        if (protectCommands && !transactional)
            throw new InvalidOperationException("业务命令参与消费事务需要启用工作单元。");
        services.TryAddScoped<THandler>();
        services.TryAddSingleton<IIntegrationConsumer, IntegrationConsumer>();
        services.AddSingleton(new ConsumerRoute(group, topic, typeof(T)));
        services.AddSingleton(new Subscription(group, topic, transactional, deduplicate, protectCommands, options, Invoke));
        builder.RequireProvider<IMessageAuthorizer>();
        if (transactional) builder.RequireProvider<IUnitOfWorkManager>();
        if (deduplicate)
        {
            builder.RequireProvider<IIdempotencyStore>();
            services.AddSingleton<INexDddConfigurationCheck>(new StoreCheck(services, group, topic, transactional));
        }
        return builder;

        // 反序组合消费行为后顺序进入，验证通过才标记已进入业务，以便失败时判断能否安全释放占位。
        static async Task Invoke(IServiceProvider sp, IntegrationEnvelope envelope, Action entering, CancellationToken ct)
        {
            var item = envelope.Data.Deserialize<T>() ?? throw new JsonException();
            foreach (var validator in sp.GetServices<IInputValidator<T>>())
            {
                var errors = await validator.ValidateAsync(item, ct);
                if (errors.Count > 0) throw new InputValidationException(errors);
            }
            Func<CancellationToken, Task> next = token => sp.GetRequiredService<THandler>().HandleAsync(item, envelope, token);
            // 与命令管线相同，反向构造保证消费行为按注册顺序进入。
            foreach (var behavior in sp.GetServices<IConsumptionBehavior<T>>().Reverse())
            {
                var inner = next;
                next = token => behavior.InvokeAsync(item, envelope, inner, token);
            }
            ct.ThrowIfCancellationRequested();
            // 只在验证通过且即将进入业务时标记，失败清理据此区分是否可能已经产生效果。
            entering();
            await next(ct);
        }
    }

    /// <summary>与默认单服务解析顺序一致，只检查最终选中的类型，工厂和动态能力仍由消费入口核实。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="group">独立完成本类消息处理的消费组名称。</param>
    /// <param name="topic">由集成事件契约名称及版本组成的主题。</param>
    /// <param name="transaction">此订阅要求的存储事务能力。</param>
    private sealed class StoreCheck(IServiceCollection services, string group, string topic, bool transaction)
        : INexDddConfigurationCheck
    {
        /// <summary>检查最终默认幂等存储声明的事务能力是否匹配订阅，动态实现仍由消费入口再次核实。</summary>
        public void Validate()
        {
            var descriptor = services.LastOrDefault(s => !s.IsKeyedService && s.ServiceType == typeof(IIdempotencyStore));
            var type = descriptor?.ImplementationType ?? descriptor?.ImplementationInstance?.GetType();
            var capability = type?.GetCustomAttribute<StoreTransactionAttribute>();
            if (capability == null || capability.Transactional == transaction) return;
            var registration = transaction ? "AddDatabaseIdempotency" : "AddRedisIdempotency";
            throw new InvalidOperationException(
                $"消费组 {group} 的主题 {topic} 需要 Transactional={transaction}，默认存储 {type!.Name} 实际 Transactional={capability.Transactional}。请用 {registration} 配置匹配的默认存储，或核对消费事务模式。");
        }
    }
}
