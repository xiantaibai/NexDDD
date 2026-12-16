using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.Domain;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>绑定创建时已验证的租户与主体，防止切换范围后复用旧连接和跟踪对象。</summary>
public abstract class TenantDbContext(DbContextOptions options, ICurrentContext current) : DbContext(options)
{
    private readonly TenantScope _scope = current.Tenant;
    private readonly Actor _actor = current.Actor;

    internal long ActiveTenant
    {
        get
        {
            CheckScope();
            return current.RequireId();
        }
    }

    internal void CheckScope()
    {
        if (current.Tenant != _scope || current.Actor != _actor || _scope.Kind == TenantKind.Unresolved)
            throw new UnauthorizedAccessException("请在有效的租户范围内重新获取数据上下文。");
    }
}

/// <summary>对普通查询、特权投影和集合写入叠加当前业务的数据范围。</summary>
internal static class AccessFilters
{
    internal const string Tenant = "NexDDD.Tenant";
    internal const string Deleted = "NexDDD.Deleted";

    internal static void Map(ModelBuilder model, Type type, TenantDbContext? db)
    {
        var mapping = model.Entity(type);
        var row = Expression.Parameter(type, "row");
        if (typeof(ISoftDelete).IsAssignableFrom(type))
        {
            mapping.Property<bool>("IsDeleted").IsConcurrencyToken();
            mapping.HasQueryFilter(Deleted, Expression.Lambda(Expression.Not(Expression.Property(row, "IsDeleted")), row));
        }
        if (typeof(IHasTenant).IsAssignableFrom(type))
        {
            if (db is null)
                throw new InvalidOperationException("租户模型须继承 TenantDbContext 并调用 ConfigureNexDDD(this)。");
            mapping.Property<long?>("TenantId").IsRequired().IsConcurrencyToken();
            var active = Expression.Property(Expression.Constant(db), nameof(TenantDbContext.ActiveTenant));
            var equals = Expression.Equal(Expression.Property(row, "TenantId"), Expression.Convert(active, typeof(long?)));
            mapping.HasQueryFilter(Tenant, Expression.Lambda(equals, row));
        }
    }

    internal static IQueryable<T> Restrict<T>(this EfSession session, bool write = false) where T : class
    {
        if (session.Context is TenantDbContext db) db.CheckScope();
        var query = session.Context.Set<T>().AsQueryable();
        foreach (var rule in session.Services.GetServices<IDataRule<T>>())
        {
            var filter = write ? rule.Write : rule.Read;
            if (write) AccessInterceptor.CheckFields(session.Context.Model.FindEntityType(typeof(T))!, filter);
            query = query.Where(filter);
        }
        return query;
    }
}

/// <summary>仅按专项授权执行限定范围的无跟踪投影，不向调用者交付可供集合写入的查询对象。</summary>
internal sealed class RestrictedReader<T>(EfSession session, ICurrentTenant current, IServiceProvider services)
    : IRestrictedReader<T> where T : class
{
    public async Task<IReadOnlyList<TResult>> DeletedAsync<TResult>(Expression<Func<T, TResult>> select,
        CancellationToken ct = default)
    {
        if (!typeof(ISoftDelete).IsAssignableFrom(typeof(T)) ||
            services.GetService<IExtendedReadAccess>()?.CanReadDeleted(typeof(T)) != true)
            throw new UnauthorizedAccessException();
        return await session.Restrict<T>().AsNoTracking().IgnoreQueryFilters([AccessFilters.Deleted])
            .Where(row => EF.Property<bool>(row, "IsDeleted")).Select(select).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TResult>> AcrossAsync<TResult>(IEnumerable<long> tenants,
        Expression<Func<T, TResult>> select, CancellationToken ct = default)
    {
        var ids = tenants.Distinct().ToArray();
        var policy = services.GetService<IExtendedReadAccess>();
        if (current.Tenant.Kind != TenantKind.Host || !typeof(IHasTenant).IsAssignableFrom(typeof(T))
            || ids.Length == 0 || ids.Any(id => policy?.CanReadSharedTenant(typeof(T), id) != true))
            throw new UnauthorizedAccessException();
        return await session.Restrict<T>().AsNoTracking().IgnoreQueryFilters([AccessFilters.Tenant])
            .Where(row => ids.Contains(EF.Property<long?>(row, "TenantId")!.Value))
            .Select(select).ToListAsync(ct);
    }
}

/// <summary>在保存前验证归属和业务范围，使用并发条件核对数据库原值并将软删除转换为更新。</summary>
internal sealed class AccessInterceptor(IServiceProvider services) : SaveChangesInterceptor
{
    private void Check(DbContext? context)
    {
        if (context is null) return;
        if (context is TenantDbContext bound) bound.CheckScope();
        var changes = context.ChangeTracker.Entries().Where(e =>
            e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        foreach (var entry in changes)
        {
            if (entry.Entity is IHasTenant)
            {
                var id = (context as TenantDbContext)?.ActiveTenant ?? throw new UnauthorizedAccessException();
                var owner = entry.Property("TenantId");
                if (!owner.Metadata.IsConcurrencyToken || owner.CurrentValue is long value && value != id ||
                    entry.State != EntityState.Added && (!Equals(owner.OriginalValue, id) || !Equals(owner.CurrentValue, id)))
                    throw new UnauthorizedAccessException("记录归属不匹配。");
                if (entry.State == EntityState.Added) owner.CurrentValue = id;
                else owner.IsModified = false;
            }
            if (entry.Entity is ISoftDelete && entry.State != EntityState.Added)
            {
                var deleted = entry.Property("IsDeleted");
                if (Equals(deleted.OriginalValue, true))
                    throw new UnauthorizedAccessException("禁止普通写入已删除记录。");
                if (entry.State == EntityState.Deleted)
                {
                    entry.State = EntityState.Unchanged;
                    deleted.CurrentValue = true;
                    deleted.IsModified = true;
                }
            }
        }

        // 权限谓词只在同一次保存、同一个映射类型内复用，避免跨租户缓存有状态规则。
        var catalog = services.GetRequiredService<IServiceProviderIsService>();
        foreach (var group in changes.GroupBy(entry => entry.Metadata))
        {
            var type = group.Key.ClrType;
            if (!catalog.IsService(typeof(IDataRule<>).MakeGenericType(type)))
                continue;
            var check = typeof(AccessInterceptor).GetMethod(nameof(CheckRules),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .MakeGenericMethod(type).CreateDelegate<Action<IGrouping<IEntityType, EntityEntry>>>(this);
            check(group);
        }
    }

    private void CheckRules<T>(IGrouping<IEntityType, EntityEntry> group) where T : class
    {
        foreach (var rule in services.GetServices<IDataRule<T>>())
        {
            var predicate = rule.Write;
            CheckFields(group.Key, predicate);
            var allowed = predicate.Compile();
            foreach (var entry in group)
            {
                if (entry.State != EntityState.Added && !allowed((T)entry.OriginalValues.ToObject()) ||
                    entry.State != EntityState.Deleted && !allowed((T)entry.Entity))
                    throw new UnauthorizedAccessException("写入超出授权范围。");
            }
        }
    }

    internal static void CheckFields<T>(IEntityType entity, Expression<Func<T, bool>> filter) =>
        new GuardFields(entity, filter.Parameters[0]).Visit(filter.Body);

    /// <summary>要求影响写授权的实体字段参与数据库并发校验，拒绝无法核对的实体方法。</summary>
    private sealed class GuardFields(IEntityType entity, ParameterExpression row) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression != row) return base.VisitMember(node);
            var prop = entity.FindProperty(node.Member.Name);
            if (prop is null || !(prop.IsConcurrencyToken || prop.IsPrimaryKey()))
                throw new InvalidOperationException("写入权限依赖的字段须配置为并发令牌。");
            return node;
        }

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == row ? throw new InvalidOperationException("写入权限必须显式使用可核对的字段。") : node;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    {
        Check(data.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken ct = default) => ValueTask.FromResult(SavingChanges(data, result));
}
