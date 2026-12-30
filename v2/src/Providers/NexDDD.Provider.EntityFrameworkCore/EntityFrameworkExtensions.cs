using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Context;
using NexDDD.Domain;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在当前作用域绑定唯一写上下文，具体数据库驱动由宿主选择。</summary>
public static class EntityFrameworkExtensions
{
    /// <summary>用宿主提供的选项配置写库、默认仓储及工作单元，重复登记时拒绝覆盖。</summary>
    /// <typeparam name="TContext">当前业务写上下文。</typeparam>
    /// <param name="builder">框架服务注册入口。</param>
    /// <param name="configure">具体数据库的配置。</param>
    /// <returns>可继续登记服务的构建器。</returns>
    public static INexDddBuilder AddEntityFrameworkCore<TContext>(this INexDddBuilder builder,
        Action<DbContextOptionsBuilder> configure) where TContext : DbContext =>
        builder.AddEntityFrameworkCore<TContext>((_, options) => configure(options));

    /// <summary>用当前作用域解析配置所需服务，绑定唯一写库和受限查询，拒绝重复工作单元或无效生命周期。</summary>
    /// <typeparam name="TContext">每个作用域独立创建的写上下文。</typeparam>
    /// <param name="builder">框架服务注册入口。</param>
    /// <param name="configure">使用当前业务范围配置数据库和业务拦截器。</param>
    /// <returns>已登记保存检查的构建器，生命周期或工作单元冲突时拒绝注册。</returns>
    public static INexDddBuilder AddEntityFrameworkCore<TContext>(this INexDddBuilder builder,
        Action<IServiceProvider, DbContextOptionsBuilder> configure) where TContext : DbContext
    {
        var services = builder.Services;
        if (services.Any(d => !d.IsKeyedService && (d.ServiceType == typeof(EfSession) ||
            d.ServiceType == typeof(IUnitOfWorkManager) || d.ServiceType == typeof(TContext) && d.Lifetime != ServiceLifetime.Scoped)))
            throw new InvalidOperationException($"请仅注册一个默认工作单元，且 {typeof(TContext).Name} 必须使用 Scoped 生命周期。");

        services.AddDbContext<TContext>((sp, options) =>
        {
            configure(sp, options);
            options.AddInterceptors(new AccessInterceptor(sp, new AuditInterceptor(
                sp.GetRequiredService<ICurrentContext>(), sp.GetRequiredService<TimeProvider>())));
        });
        services.AddScoped(sp => new EfSession(sp.GetRequiredService<TContext>(), sp));
        services.AddScoped<IUnitOfWorkManager, EfUnitOfWorkManager>();
        builder.AddCommandBehavior(typeof(UnitOfWorkBehavior<,>));
        services.TryAddScoped(typeof(IRestrictedReader<>), typeof(RestrictedReader<>));
        services.TryAddScoped(typeof(ILinqQuery<>), typeof(EfQuery<>));
        services.TryAddScoped(typeof(IReadRepository<,>), typeof(EfReadRepository<,>));
        services.TryAddScoped(typeof(IRepository<,>), typeof(EfRepository<,>));
        services.TryAddScoped(typeof(IBulkRepository<,>), typeof(EfBulkRepository<,>));
        return builder;
    }

    /// <summary>保留已有适配器使用的写上下文入口，与新入口共享作用域及事务。</summary>
    public static DbContext GetNexDddWriteContext(this IServiceProvider services) => services.GetWriteDbContext();

    /// <summary>取得当前业务写上下文，适配器不能单独提交或释放。未配置 EF Core 时解析失败。</summary>
    /// <param name="services">已开启业务作用域的服务容器。</param>
    /// <returns>由该作用域管理的唯一写上下文。</returns>
    public static DbContext GetWriteDbContext(this IServiceProvider services) =>
        services.GetRequiredService<EfSession>().Context;

    /// <summary>在业务映射之后应用标识、事件和并发约定。</summary>
    public static ModelBuilder ConfigureNexDDD(this ModelBuilder model, TenantDbContext? db = null)
    {
        foreach (var entity in model.Model.GetEntityTypes().ToArray())
        {
            var type = entity.ClrType;
            if (entity.IsOwned() || entity.BaseType is not null)
                continue;
            AccessFilters.Map(model, type, db);
            var identity = type.GetInterfaces().SingleOrDefault(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntity<>));
            if (identity is null)
                continue;

            var mapping = model.Entity(type);
            mapping.Property(identity.GenericTypeArguments[0], "Id").ValueGeneratedNever();
            mapping.HasKey("Id");
            if (typeof(IDomainEventSource).IsAssignableFrom(type))
                mapping.Ignore(nameof(IDomainEventSource.PendingEvents));
            if (typeof(IHasVersion).IsAssignableFrom(type))
                mapping.Property<long>(nameof(IHasVersion.Version)).IsConcurrencyToken();
        }
        return model;
    }
}

/// <summary>以一个明确的会话关联仓储和事务，避免覆盖宿主已有的 DbContext 服务。</summary>
internal sealed record EfSession(DbContext Context, IServiceProvider Services);
