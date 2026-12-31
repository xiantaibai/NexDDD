using NexDDD.Diagnostics;
using System.ComponentModel.DataAnnotations;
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
    /// <summary>登记作用域内的统一调度器、事件队列和并发重试入口，各调度接口共享同一实例。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    internal static void AddDispatching(IServiceCollection services)
    {
        services.TryAddSingleton(sp => new RegistrationCatalog(services, sp));
        services.TryAddScoped<DomainEventQueue>();
        // 只有依赖事务状态的模块才需要单独解析上下文，普通命令不占用第二个作用域缓存槽。
        services.TryAddScoped(sp => sp.GetRequiredService<IDispatcher>() as CommandExecution
            ?? new CommandExecution(sp.GetRequiredService<DispatchFeatures>()));
        services.TryAddSingleton<DispatchFeatures>();
        services.TryAddScoped<IConcurrencyRetry, ConcurrencyRetry>();
        services.TryAddScoped<IDispatcher, Dispatcher>();
        services.TryAddScoped<ICommandDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
        services.TryAddScoped<IQueryDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
        services.TryAddScoped<IDomainEventDispatcher>(sp => sp.GetRequiredService<IDispatcher>());
    }

    /// <summary>为当前容器配置事件中的命令检测，登记时复制参数，拒绝冲突注册、非法枚举或不安全的上限。</summary>
    /// <param name="builder">当前应用的注册入口。</param>
    /// <param name="configure">设置检测模式、追踪和数量边界的同步回调。</param>
    /// <returns>原有构建器，可继续登记处理器和提供程序。</returns>
    public static INexDddBuilder ConfigureDomainEventCommands(this INexDddBuilder builder,
        Action<DomainEventCommandOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (builder.Services.Any(d => d.ServiceType == typeof(EventCommandPolicy)))
            throw new InvalidOperationException("领域事件命令策略只能配置一次。");
        var options = new DomainEventCommandOptions();
        configure(options);
        if (!Enum.IsDefined(options.Detection))
            throw new ArgumentOutOfRangeException(nameof(options.Detection));
        if (options.MaxDepth is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(options.MaxDepth));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxCommandsPerRoot);
        builder.Services.AddSingleton(new EventCommandPolicy(options));
        return builder;
    }

    /// <summary>显式登记一个处理器的全部已知契约，缺少可识别契约时立即报告配置错误。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <typeparam name="T">需要显式登记的具体处理器类型。</typeparam>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddHandler<T>(this INexDddBuilder builder) where T : class =>
        builder.Register(typeof(T), required: true);

    /// <summary>仅扫描指定程序集中的可实例化封闭类型，登记命令、查询和领域事件处理器。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="assemblies">仅限本次明确允许扫描的程序集集合。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddHandlersFrom(this INexDddBuilder builder, params Assembly[] assemblies)
    {
        foreach (var type in assemblies.Distinct().SelectMany(a => a.DefinedTypes)
                     .Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters))
            builder.Register(type, required: false);
        return builder;
    }

    /// <summary>识别处理器实现的泛型契约，检查重复注册并建立强类型调用委托；事件允许不同订阅者。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="type">待登记或校验的实现类型。</param>
    /// <param name="required">是否要求该类型至少实现一个已知处理器契约。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    private static INexDddBuilder Register(this INexDddBuilder builder, Type type, bool required)
    {
        var found = false;
        var contracts = type.GetInterfaces().Where(RegistrationCatalog.IsHandler).ToArray();
        var shared = contracts.Length > 1 && !OwnsResources(type);
        foreach (var contract in contracts)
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
            var existing = services.FirstOrDefault(d => !d.IsKeyedService && d.ServiceType == contract &&
                (method != nameof(Event) || d.ImplementationType == type));
            if (existing != null || services.Any(d => !d.IsKeyedService &&
                    d.ImplementationInstance is HandlerBinding binding && binding.Contract == contract && binding.Implementation == type))
                throw NexDiagnostics.Failure("NEX1002", $"重复注册处理器 {contract}，已有 {existing?.ImplementationType?.FullName ?? (existing == null ? type.FullName : "自定义注册")}，" +
                    $"再次登记 {type.FullName}。请检查 AddHandler 与 AddHandlersFrom 是否重复覆盖了同一契约。");

            if (!found)
                services.AddScoped<INexDddConfigurationCheck>(sp =>
                    new HandlerCheck(type, sp.GetRequiredService<IServiceProviderIsKeyedService>()));
            found = true;
            ServiceDescriptor? alias = null;
            if (method != nameof(Event))
            {
                if (shared)
                {
                    services.TryAddScoped(type);
                    // 具体类型已按作用域缓存，接口只负责转发，避免重复加入容器的作用域字典。
                    alias = ServiceDescriptor.Transient(contract, sp => sp.GetRequiredService(type));
                    services.Add(alias);
                }
                else services.AddScoped(contract, type);
            }
            services.AddSingleton(new HandlerBinding(contract, type, alias));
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
        services.AddSingleton<RequestPlan>(static root =>
        {
            var owner = root.GetRequiredService<RegistrationCatalog>().Owner(typeof(ICommandHandler<T, R>));
            return Pipeline.Create<T, ICommand<R>, R>(root, true, (sp, item, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ((ICommandHandler<T, R>)sp.GetRequiredService(owner)).HandleAsync((T)item, token);
            });
        });
    }

    /// <summary>为查询类型登记带读取标记的调用委托，复用管线且不混入命令专用行为。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="_">为统一注册委托签名保留的类型参数，此处不使用。</param>
    /// <typeparam name="T">需要绑定读取管线的查询类型。</typeparam>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    private static void Query<T, R>(IServiceCollection services, Type _) where T : IQuery<R>
    {
        services.AddSingleton<RequestPlan>(static root =>
        {
            var owner = root.GetRequiredService<RegistrationCatalog>().Owner(typeof(IQueryHandler<T, R>));
            return Pipeline.Create<T, IQuery<R>, R>(root, false, (sp, item, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ((IQueryHandler<T, R>)sp.GetRequiredService(owner)).HandleAsync((T)item, token);
            });
        });
    }

    /// <summary>按事件类型登记一个订阅者委托，订阅者实例在实际分发的作用域内解析。</summary>
    /// <param name="services">当前宿主的服务注册集合，用于登记实现及其生命周期。</param>
    /// <param name="implementation">当前事件订阅者的具体实现类型。</param>
    /// <typeparam name="T">需要绑定订阅者的领域事件类型。</typeparam>
    private static void Event<T>(IServiceCollection services, Type implementation) where T : IDomainEvent
    {
        services.TryAddScoped(implementation);
        if (OwnsResources(implementation))
            services.AddScoped<IDomainEventHandler<T>>(sp =>
                new EventReference<T>((IDomainEventHandler<T>)sp.GetRequiredService(implementation)));
        else services.AddTransient(typeof(IDomainEventHandler<T>), sp => sp.GetRequiredService(implementation));
        services.AddSingleton(new EventSubscription(typeof(T), implementation, (sp, item, ct) =>
            ((IDomainEventHandler<T>)sp.GetRequiredService(implementation)).HandleAsync((T)item, ct)));
    }

    /// <summary>识别由容器负责释放的实现，避免把同一个可释放对象作为多个工厂的返回值。</summary>
    /// <param name="type">候选处理器的具体类型。</param>
    /// <returns>需要同步或异步释放时返回真。</returns>
    private static bool OwnsResources(Type type) =>
        typeof(IDisposable).IsAssignableFrom(type) || typeof(IAsyncDisposable).IsAssignableFrom(type);

    /// <summary>按调用顺序登记同时适用于命令和查询的行为，类型可为封闭实现或双参数开放泛型。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="type">待登记或校验的实现类型。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, null);

    /// <summary>按调用顺序登记仅包裹命令的行为，查询执行时跳过该登记。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="type">待登记或校验的实现类型。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddCommandBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, true);

    /// <summary>按调用顺序登记仅包裹查询的行为，命令执行时跳过该登记。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="type">待登记或校验的实现类型。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    public static INexDddBuilder AddQueryBehavior(this INexDddBuilder builder, Type type) =>
        builder.Behavior(type, false);

    // 后注册的标准行为只插到次序更靠后的标准行为前，不调整业务行为彼此的相对位置。
    private static readonly Type[] Standard = [typeof(ValidationBehavior<,>), typeof(IdempotencyBehavior<,>),
        typeof(CommandQueueBehavior<,>), typeof(CommandLockBehavior<,>), typeof(UnitOfWorkBehavior<,>)];

    /// <summary>核对验证、幂等、排队、锁和工作单元的标准相对顺序，拒绝重复或逆序的标准行为。</summary>
    /// <param name="provider">用于检查管线或执行能力的服务容器。</param>
    /// <param name="warning">可选的开发环境提醒接收器，省略时不扫描验证特性。</param>
    internal static void ValidatePipeline(IServiceProvider provider, Action<string>? warning)
    {
        provider.GetService<RegistrationCatalog>()?.Validate();
        foreach (var plan in provider.GetServices<RequestPlan>())
        {
            var steps = plan.Behaviors?.Value;
            if (warning == null || steps?.Any(t => t.IsGenericType &&
                    t.GetGenericTypeDefinition() == typeof(ValidationBehavior<,>)) == true) continue;
            var request = plan.RequestType;
            if (typeof(IValidatableObject).IsAssignableFrom(request) || request.IsDefined(typeof(ValidationAttribute), true) ||
                request.GetProperties().Any(p => p.IsDefined(typeof(ValidationAttribute), true)))
                warning($"NEX1007 请求 {request} 声明了输入校验规则，但未启用验证行为。请在原构建器上追加 AddValidation()，或使用已启用验证的 AddNexDDD<T>() 或 AddNexDDDWeb<T>()。");
        }
        var last = -1;
        foreach (var step in provider.GetServices<BehaviorRegistration>())
        {
            if (step.Write == false) continue;
            var index = Array.IndexOf(Standard, step.Implementation);
            if (index < 0) continue;
            if (index <= last)
                throw new InvalidOperationException($"命令管线 {step.Implementation.Name} 顺序错误或重复。请检查 " +
                    "AddValidation、幂等、AddCommandQueue、AddCommandLock、AddEntityFrameworkCore，避免重复添加标准行为。");
            last = index;
        }
    }

    /// <summary>验证行为可实例化且实现通用管线契约，再记录其适用范围和注册顺序。</summary>
    /// <param name="builder">当前宿主的链式注册入口。</param>
    /// <param name="type">待登记或校验的实现类型。</param>
    /// <param name="write">是否为命令写入路径，用于筛选行为和诊断分类。</param>
    /// <returns>当前注册入口，供继续配置其他能力。</returns>
    private static INexDddBuilder Behavior(this INexDddBuilder builder, Type type, bool? write)
    {
        if (type.IsAbstract || (type.ContainsGenericParameters && (!type.IsGenericTypeDefinition ||
                type.GetGenericArguments().Length != 2)) ||
            !type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IBehavior<,>)))
            throw new ArgumentException($"行为 {type} 必须实现 IBehavior<TRequest,TResult>。");
        builder.Services.TryAddScoped(type);
        var step = ServiceDescriptor.Singleton(new BehaviorRegistration(type, write));
        var rank = write == false ? -1 : Array.IndexOf(Standard, type);
        var next = rank < 0 ? null : builder.Services.FirstOrDefault(d => !d.IsKeyedService &&
            d.ImplementationInstance is BehaviorRegistration { Write: not false } other &&
            Array.IndexOf(Standard, other.Implementation) > rank);
        if (next == null) builder.Services.Add(step);
        else builder.Services.Insert(builder.Services.IndexOf(next), step);
        return builder;
    }
}
