using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Provider.EntityFrameworkCore;

/// <summary>租户授权和商户读写范围使用本次请求的可信操作人。</summary>
sealed class Session : ITenantAccess, IDataRule<Meter>
{
    public required User Subject { get; set; }
    public bool CanEnter(Actor actor, TenantScope scope) => actor.Kind == ActorKind.User && actor.Id == Subject.Id &&
        scope.Id == Subject.Tenant && scope.Id > 0;
    public Expression<Func<Meter, bool>> Read => x => Subject.Merchant == null || x.Merchant == Subject.Merchant;
    public Expression<Func<Meter, bool>> Write => x => Subject.CanWrite &&
        (Subject.Merchant == null || x.Merchant == Subject.Merchant);
}

/// <summary>先建立操作人与租户范围，再解析工作单元、仓储和查询。</summary>
static class Setup
{
    public static ServiceProvider Build(string connection, IInterceptor observer)
    {
        var services = new ServiceCollection();
        services.AddScoped<Registry>().AddScoped<Lookup>();
        services.AddScoped<IDataRule<Meter>>(sp => (Session)sp.GetRequiredService<ITenantAccess>());
        services.AddNexDDD().AddMultiTenancy<Session>((_, _) => connection)
            .AddEntityFrameworkCore<MeterDb>(o => o.UseNpgsql(connection).AddInterceptors(observer));
        return services.BuildServiceProvider(true);
    }

    public static async Task<T> Run<T>(ServiceProvider root, User user, long tenant, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        ((Session)sp.GetRequiredService<ITenantAccess>()).Subject = user;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.User, user.Id));
        using var target = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(tenant));
        return await action(sp);
    }
}

/// <summary>映射表号唯一约束，写入授权所依赖的商户也必须进入条件。</summary>
sealed class MeterDb(DbContextOptions<MeterDb> options, ICurrentContext current) : TenantDbContext(options, current)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        var meter = model.Entity<Meter>();
        meter.HasIndex(x => new { x.TenantId, x.Number }).IsUnique().HasDatabaseName("meter_number");
        meter.Property(x => x.Merchant).IsConcurrencyToken();
        model.ConfigureNexDDD(this);
    }
}
