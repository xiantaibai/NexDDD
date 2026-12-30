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
/// <param name="services">本次业务作用域的服务，权限表达式只在本批次内使用。</param>
/// <param name="audit">在授权和版本推进之后登记同事务审计的组件。</param>
internal sealed class AccessInterceptor(IServiceProvider services, AuditInterceptor audit) : SaveChangesInterceptor
{
    /// <summary>一次收集跟踪快照，依次检查权限、推进并发版本并追加审计。任一步失败都中止保存。</summary>
    /// <param name="context">正在保存的上下文，缺失时不处理。</param>
    private void Check(DbContext? context)
    {
        if (context is null) return;
        if (context is TenantDbContext bound) bound.CheckScope();
        var changes = context.ChangeTracker.Entries().Where(e =>
            e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        if (changes.Length == 0) return;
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
        // 复用相同的条目引用，软删除转换和版本推进对审计可见。EF 写入前仍执行最终变更检测。
        VersionInterceptor.Advance(changes);
        audit.Capture(context, changes);
    }

    /// <summary>逐条核对本次写入的原值及新值，拒绝跨权限范围的修改。</summary>
    /// <typeparam name="T">当前映射对应的实体类型。</typeparam>
    /// <param name="group">当前批次中映射相同的所有变更。</param>
    private void CheckRules<T>(IGrouping<IEntityType, EntityEntry> group) where T : class
    {
        // 单行保存只需一至两次判断。减少临时动态方法的编译开销，批量写入仍摊销完整编译成本。
        var single = group.TryGetNonEnumeratedCount(out var count) && count == 1;
        foreach (var rule in services.GetServices<IDataRule<T>>())
        {
            var predicate = rule.Write;
            var compatible = CheckFields(group.Key, predicate);
            var allowed = predicate.Compile(preferInterpretation: single && compatible);
            foreach (var entry in group)
            {
                if (entry.State != EntityState.Added && !allowed((T)entry.OriginalValues.ToObject()) ||
                    entry.State != EntityState.Deleted && !allowed((T)entry.Entity))
                    throw new UnauthorizedAccessException("写入超出授权范围。");
            }
        }
    }

    /// <summary>在执行写入规则前拒绝依赖非主键且未配置并发保护的实体字段。</summary>
    /// <typeparam name="T">规则适用的实体类型。</typeparam>
    /// <param name="entity">当前模型中的映射。</param>
    /// <param name="filter">本次写入使用的权限表达式。</param>
    /// <returns>字段全部合法后，返回该表达式是否可走单行写入的解释执行路径。任何非法字段直接抛错。</returns>
    internal static bool CheckFields<T>(IEntityType entity, Expression<Func<T, bool>> filter)
    {
        var guard = new GuardFields(entity, filter.Parameters[0]);
        guard.Visit(filter.Body);
        return guard.CanInterpret;
    }

    /// <summary>要求影响写授权的实体字段参与数据库并发校验，拒绝无法核对的实体方法。</summary>
    /// <param name="entity">实体映射及其并发字段。</param>
    /// <param name="row">表达式的实体形参。</param>
    private sealed class GuardFields(IEntityType entity, ParameterExpression row) : ExpressionVisitor
    {
        /// <summary>表达式涉及不能装箱的中间值时，须使用完整编译路径。</summary>
        internal bool CanInterpret { get; private set; } = true;

        /// <summary>在已有字段检查期间识别数组成员检查中的 ReadOnlySpan 等栈上类型，始终继续检查全部节点。</summary>
        /// <param name="node">当前表达式节点，可为空。</param>
        /// <returns>保留原表达式和当前请求闭包，不缓存主体、权限值或规则实例。</returns>
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node)
        {
            if (node != null && (node.Type.IsByRefLike || node.Type.IsByRef || node.Type.IsPointer))
                CanInterpret = false;
            return base.Visit(node);
        }

        /// <summary>区分实体字段访问与表达式中其他上下文成员。</summary>
        /// <param name="node">待检查的成员。</param>
        /// <returns>通过并发保护检查的表达式，未保护的实体字段会触发异常。</returns>
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression != row) return base.VisitMember(node);
            var prop = entity.FindProperty(node.Member.Name);
            if (prop is null || !(prop.IsConcurrencyToken || prop.IsPrimaryKey()))
                throw new InvalidOperationException("写入权限依赖的字段须配置为并发令牌。");
            return node;
        }

        /// <summary>拒绝将整行传递给无法核对字段依赖的方法。</summary>
        /// <param name="node">出现的形参。</param>
        /// <returns>非实体形参直接保留，实体形参直接使用时抛出异常。</returns>
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == row ? throw new InvalidOperationException("写入权限必须显式使用可核对的字段。") : node;
    }

    /// <summary>在同步写入前执行整批授权、版本和审计步骤。</summary>
    /// <param name="data">待保存的业务上下文。</param>
    /// <param name="result">上游拦截结果。</param>
    /// <returns>成功保留已有结果，配置和权限错误会阻断保存。</returns>
    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    {
        Check(data.Context);
        return result;
    }

    /// <summary>异步保存共用同步的内存检查，数据库写入和取消仍由 EF 执行。</summary>
    /// <param name="data">待保存的业务上下文。</param>
    /// <param name="result">上游拦截结果。</param>
    /// <param name="ct">数据库保存操作的取消信号。</param>
    /// <returns>内存检查完成后返回已有结果，异常向外传播。</returns>
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken ct = default) => ValueTask.FromResult(SavingChanges(data, result));
}
