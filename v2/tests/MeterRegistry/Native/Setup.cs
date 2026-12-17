using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>按请求绑定已验证的操作人，其租户和商户在整个作用域内固定。</summary>
sealed class Session
{
    public required User Subject { get; set; }
}

/// <summary>每个请求新建作用域，先检查租户成员资格再创建上下文。</summary>
static class Setup
{
    public static ServiceProvider Build(string connection, IInterceptor observer)
    {
        var services = new ServiceCollection();
        services.AddScoped<Session>().AddScoped<Registry>().AddScoped<Lookup>();
        services.AddDbContext<MeterDb>(o => o.UseNpgsql(connection).AddInterceptors(observer));
        return services.BuildServiceProvider(true);
    }

    public static async Task<T> Run<T>(ServiceProvider root, User user, long tenant, Func<IServiceProvider, Task<T>> action)
    {
        if (user.Tenant != tenant || tenant <= 0) throw new UnauthorizedAccessException();
        await using var scope = root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Session>().Subject = user;
        return await action(scope.ServiceProvider);
    }
}

/// <summary>租户、商户与版本写入条件和只读范围使用同一份授权数据。</summary>
sealed class MeterDb(DbContextOptions<MeterDb> options, Session session) : DbContext(options)
{
    private User Subject => session.Subject;

    protected override void OnModelCreating(ModelBuilder model)
    {
        var meter = model.Entity<Meter>();
        meter.HasIndex(x => new { x.TenantId, x.Number }).IsUnique().HasDatabaseName("meter_number");
        meter.Property(x => x.Merchant).IsConcurrencyToken();
        meter.Property(x => x.TenantId).IsRequired().IsConcurrencyToken();
        meter.Property(x => x.Version).IsConcurrencyToken();
        meter.HasQueryFilter(x => x.TenantId == Subject.Tenant &&
            (Subject.Merchant == null || x.Merchant == Subject.Merchant));
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        foreach (var entry in ChangeTracker.Entries<Meter>().Where(e => e.State != EntityState.Unchanged))
        {
            var owner = entry.Property(x => x.TenantId);
            var merchant = entry.Property(x => x.Merchant);
            var added = entry.State == EntityState.Added;
            if (!Subject.CanWrite || owner.CurrentValue is long tenant && tenant != Subject.Tenant ||
                !added && owner.OriginalValue != Subject.Tenant ||
                Subject.Merchant != null && (merchant.CurrentValue != Subject.Merchant ||
                    !added && merchant.OriginalValue != Subject.Merchant))
                throw new UnauthorizedAccessException();
            owner.CurrentValue = Subject.Tenant;
            var version = entry.Property(x => x.Version);
            version.CurrentValue = added ? 1 : checked(version.OriginalValue + 1);
        }
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
    }
}
