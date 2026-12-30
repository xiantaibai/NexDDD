using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using NexDDD.Domain;
using NexDDD.Repositories;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在数据库中筛选和投影，默认返回无跟踪结果。</summary>
/// <param name="session">当前业务范围内的上下文及访问限制。</param>
internal class EfReadRepository<T, TId>(EfSession session) : IReadRepository<T, TId>
    where T : class, IEntity<TId> where TId : notnull
{
    protected DbContext Context => session.Context;
    /// <summary>读取仓储默认不将查询结果放入变更跟踪器。</summary>
    protected virtual bool TrackResults => false;

    /// <summary>先合并权限和业务条件，再由最外层仓储指定跟踪方式，避免筛选中的只读子查询使写入聚合脱离上下文。</summary>
    /// <param name="filter">包含可选同上下文子查询的业务条件。</param>
    /// <returns>等待调用者投影或执行的受限查询。</returns>
    private IQueryable<T> Filter(Expression<Func<T, bool>> filter)
    {
        var rows = session.Restrict<T>().Where(filter);
        return TrackResults ? rows.AsTracking() : rows.AsNoTracking();
    }

    /// <summary>按主键加载当前范围可见的一条记录。</summary>
    /// <param name="id">实体标识。</param>
    /// <param name="ct">数据库访问的取消信号。</param>
    /// <returns>匹配的实体，不存在或不可见时返回空。</returns>
    public Task<T?> FindAsync(TId id, CancellationToken ct = default) =>
        SingleOrDefaultAsync(x => EF.Property<TId>(x, "Id").Equals(id), ct);

    /// <summary>在数据库筛选唯一匹配项，写仓储返回当前工作单元跟踪的聚合。</summary>
    /// <param name="filter">应用于可见实体的条件。</param>
    /// <param name="ct">查询期间响应的取消信号。</param>
    /// <returns>匹配实体或空，多条匹配时抛出异常。</returns>
    public Task<T?> SingleOrDefaultAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Filter(filter).SingleOrDefaultAsync(ct);

    /// <summary>通过存在性查询判断是否有可见记录满足条件。</summary>
    /// <param name="filter">需要匹配的条件。</param>
    /// <param name="ct">传递给数据库的取消信号。</param>
    /// <returns>至少一条可见记录匹配时为真。</returns>
    public Task<bool> AnyAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Filter(filter).AnyAsync(ct);

    /// <summary>在数据库端统计权限范围内符合条件的记录。</summary>
    /// <param name="filter">待统计的条件。</param>
    /// <param name="ct">传递给数据库的取消信号。</param>
    /// <returns>符合条件的记录总数。</returns>
    public Task<long> CountAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Filter(filter).LongCountAsync(ct);

    /// <summary>先限制可见行再进行所需字段的投影。</summary>
    /// <typeparam name="R">结果元素类型。</typeparam>
    /// <param name="filter">业务筛选条件。</param>
    /// <param name="select">数据库投影表达式。</param>
    /// <param name="ct">查询期间响应的取消信号。</param>
    /// <returns>投影后的列表，没有匹配项时为空列表。</returns>
    public async Task<IReadOnlyList<R>> ListAsync<R>(Expression<Func<T, bool>> filter, Expression<Func<T, R>> select,
        CancellationToken ct = default) => await Filter(filter).Select(select).ToListAsync(ct);
}

/// <summary>只接受当前上下文加载的聚合变更，避免用外部对象图覆盖未提供的字段。</summary>
/// <param name="session">与业务事务和读取权限共用的数据库会话。</param>
internal sealed class EfRepository<T, TId>(EfSession session) : EfReadRepository<T, TId>(session), IRepository<T, TId>
    where T : class, IAggregateRoot<TId> where TId : notnull
{
    /// <summary>写入仓储加载实体时保留跟踪和原值，供变更检查与乐观并发使用。</summary>
    protected override bool TrackResults => true;

    public async Task AddAsync(T entity, CancellationToken ct = default) =>
        await Context.Set<T>().AddAsync(entity, ct);

    public void Update(T entity, long? expectedVersion = null) => CheckTracked(entity, expectedVersion);

    public void Remove(T entity, long? expectedVersion = null)
    {
        CheckTracked(entity, expectedVersion);
        Context.Set<T>().Remove(entity);
    }

    private void CheckTracked(T entity, long? expectedVersion)
    {
        var entry = Context.Entry(entity);
        if (entry.State is EntityState.Detached or EntityState.Deleted)
            throw new InvalidOperationException("请先加载聚合，再通过领域行为修改允许的字段。");
        if (expectedVersion.HasValue)
        {
            if (entity is not IHasVersion)
                throw new InvalidOperationException("该聚合未启用并发版本。");
            entry.Property(nameof(IHasVersion.Version)).OriginalValue = expectedVersion.Value;
        }
    }
}
