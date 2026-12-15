using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.DomainEvents;

namespace NexDDD.DependencyInjection;

/// <summary>显式登记处理器和行为，只扫描宿主传入的程序集。</summary>
public static class DispatchExtensions
{
    internal static void AddDispatching(IServiceCollection services)
    {
        services.TryAddScoped<DomainEventQueue>();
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

    private static void Command<T, R>(IServiceCollection services, Type _) where T : ICommand<R>
    {
        services.AddKeyedSingleton<RequestInvoker<R>>((typeof(T), true), (sp, item, ct) =>
            Pipeline.Run<T, R>(sp, (T)item, true, token =>
            {
                token.ThrowIfCancellationRequested();
                return sp.GetRequiredService<ICommandHandler<T, R>>().HandleAsync((T)item, token);
            }, ct));
    }

    private static void Query<T, R>(IServiceCollection services, Type _) where T : IQuery<R>
    {
        services.AddKeyedSingleton<RequestInvoker<R>>((typeof(T), false), (sp, item, ct) =>
            Pipeline.Run<T, R>(sp, (T)item, false, token =>
            {
                token.ThrowIfCancellationRequested();
                return sp.GetRequiredService<IQueryHandler<T, R>>().HandleAsync((T)item, token);
            }, ct));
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
