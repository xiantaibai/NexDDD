using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;
using NexDDD.Locking;
using NexDDD.Validation;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.DependencyInjection;

/// <summary>显式登记处理器和行为，只扫描宿主传入的程序集。</summary>
public static class DispatchExtensions
{
    internal static void AddDispatching(IServiceCollection services)
    {
        services.TryAddScoped<DomainEventQueue>();
        services.TryAddSingleton<DispatchFeatures>();
        services.TryAddScoped<IConcurrencyRetry, ConcurrencyRetry>();
        services.TryAddScoped<IDispatcher, Dispatcher>();
        services.TryAddScoped<ICommandDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
        services.TryAddScoped<IQueryDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
        services.TryAddScoped<IDomainEventDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
    }

    public static INexDddBuilder AddHandler<T>(this INexDddBuilder builder) where T : class =>
        builder.Register(typeof(T), required: true);

    public static INexDddBuilder AddHandlersFrom(this INexDddBuilder builder, params Assembly[] assemblies)
    {
        foreach (var type in assemblies.Distinct().SelectMany(a => a.DefinedTypes)
                     .Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters))
            builder.Register(type, required: false);
        return builder;
    }

    private static INexDddBuilder Register(this INexDddBuilder builder, Type type, bool required)
    {
        var found = false;
        foreach (var contract in type.GetInterfaces().Where(i => i.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();
            var method = definition == typeof(ICommandHandler<,>) ? nameof(Command)
                : definition == typeof(IQueryHandler<,>) ? nameof(Query)
                : definition == typeof(IDomainEventHandler<>) ? nameof(Event) : null;
            if (method is null)
                continue;

            if (type.IsAbstract || type.ContainsGenericParameters)
                throw new ArgumentException($"处理器 {type} 必须是可实例化的封闭类型。");

            var services = builder.Services;
            if (services.Any(d => !d.IsKeyedService && d.ServiceType == contract &&
                    (method != nameof(Event) || d.ImplementationType == type)))
                throw new InvalidOperationException($"重复注册处理器 {contract}。");

            found = true;
            services.AddScoped(contract, type);
            var args = contract.GenericTypeArguments;
            var factory = typeof(DispatchExtensions).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(args).CreateDelegate<Action<IServiceCollection, Type>>();
            factory(services, type);
        }
        if (required && !found)
            throw new ArgumentException($"{type} 未实现任何处理器接口。");
        return builder;
    }

    /// <summary>为命令类型登记带写入标记的调用委托，在执行时从当前作用域解析处理器并进入管线。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="_">为统一注册委托签名保留的类型参数，此处不使用。</param>
    /// <typeparam name="T">需要执行或提供保护策略的命令类型。</typeparam>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    private static void Command<T, R>(IServiceCollection services, Type _) where T : ICommand<R>
    {
        services.AddKeyedSingleton<RequestPlan<ICommand<R>, R>>(typeof(T), static (root, _) =>
            Pipeline.Create<T, ICommand<R>, R>(root, true, static (sp, item, token) =>
            {
                token.ThrowIfCancellationRequested();
                return sp.GetRequiredService<ICommandHandler<T, R>>().HandleAsync((T)item, token);
            }));
    }

    /// <summary>为查询类型登记带读取标记的调用委托，复用管线且不混入命令专用行为。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="_">为统一注册委托签名保留的类型参数，此处不使用。</param>
    /// <typeparam name="T">需要绑定读取管线的查询类型。</typeparam>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    private static void Query<T, R>(IServiceCollection services, Type _) where T : IQuery<R>
    {
        services.AddKeyedSingleton<RequestPlan<IQuery<R>, R>>(typeof(T), static (root, _) =>
            Pipeline.Create<T, IQuery<R>, R>(root, false, static (sp, item, token) =>
            {
                token.ThrowIfCancellationRequested();
                return sp.GetRequiredService<IQueryHandler<T, R>>().HandleAsync((T)item, token);
            }));
    }

    private static void Event<T>(IServiceCollection services, Type implementation) where T : IDomainEvent
    {
        services.TryAddScoped(implementation);
        services.AddKeyedSingleton<EventInvoker>(typeof(T), (sp, item, ct) =>
            ((IDomainEventHandler<T>)sp.GetRequiredService(implementation)).HandleAsync((T)item, ct));
    }

    public static INexDddBuilder AddBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, null);

    public static INexDddBuilder AddCommandBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, true);

    public static INexDddBuilder AddQueryBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, false);

    // 只为原先被拒绝的迟注册路径补入保护行为，已登记的业务行为始终保持相对顺序。
    internal static INexDddBuilder AddProtection(this INexDddBuilder builder, Type type, bool beforeLock)
    {
        var services = builder.Services;
        if (!services.Any(d => !d.IsKeyedService && d.ImplementationInstance is BehaviorRegistration item &&
            item.Implementation == typeof(UnitOfWorkBehavior<,>)))
            return builder.AddCommandBehavior(type);
        services.TryAddScoped(type);
        var boundary = services.First(d => !d.IsKeyedService && d.ImplementationInstance is BehaviorRegistration step &&
            (step.Implementation == typeof(UnitOfWorkBehavior<,>) ||
             beforeLock && step.Implementation == typeof(CommandLockBehavior<,>)));
        services.Insert(services.IndexOf(boundary), ServiceDescriptor.Singleton(new BehaviorRegistration(type, true)));
        return builder;
    }

    internal static void ValidatePipeline(IServiceProvider provider)
    {
        Type[] standard = [typeof(ValidationBehavior<,>), typeof(IdempotencyBehavior<,>),
            typeof(CommandLockBehavior<,>), typeof(UnitOfWorkBehavior<,>)];
        var last = -1;
        foreach (var step in provider.GetServices<BehaviorRegistration>())
        {
            if (step.Write == false) continue;
            var index = Array.IndexOf(standard, step.Implementation);
            if (index < 0) continue;
            if (index <= last)
                throw new InvalidOperationException($"命令管线 {step.Implementation.Name} 顺序错误或重复。请依次注册 " +
                    "AddValidation、幂等、AddCommandLock、AddEntityFrameworkCore，避免重复添加标准行为。");
            last = index;
        }
    }

    private static INexDddBuilder Behavior(this INexDddBuilder builder, Type type, bool? write)
    {
        if (type.IsAbstract || (type.ContainsGenericParameters && (!type.IsGenericTypeDefinition ||
                type.GetGenericArguments().Length != 2)) ||
            !type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IBehavior<,>)))
            throw new ArgumentException($"行为 {type} 必须实现 IBehavior<TRequest,TResult>。");
        builder.Services.TryAddScoped(type);
        builder.Services.AddSingleton(new BehaviorRegistration(type, write));
        return builder;
    }
}
