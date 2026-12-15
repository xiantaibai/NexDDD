using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using NexDDD.Domain;
using NexDDD.Repositories;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在数据库中筛选和投影，默认返回无跟踪结果。</summary>
internal class EfReadRepository<T, TId>(EfSession session) : IReadRepository<T, TId>
    where T : class, IEntity<TId> where TId : notnull
{
    protected DbContext Context => session.Context;
    protected IQueryable<T> Rows => session.Restrict<T>();
    protected virtual IQueryable<T> Source => Rows.AsNoTracking();

    public Task<T?> FindAsync(TId id, CancellationToken ct = default) =>
        Source.SingleOrDefaultAsync(x => EF.Property<TId>(x, "Id").Equals(id), ct);

    public Task<T?> SingleOrDefaultAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Source.SingleOrDefaultAsync(filter, ct);

    public Task<bool> AnyAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Source.AnyAsync(filter, ct);

    public Task<long> CountAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default) =>
        Source.LongCountAsync(filter, ct);

    public async Task<IReadOnlyList<R>> ListAsync<R>(Expression<Func<T, bool>> filter, Expression<Func<T, R>> select,
        CancellationToken ct = default) => await Source.Where(filter).Select(select).ToListAsync(ct);
}

/// <summary>只接受当前上下文加载的聚合变更，避免用外部对象图覆盖未提供的字段。</summary>
internal sealed class EfRepository<T, TId>(EfSession session) : EfReadRepository<T, TId>(session), IRepository<T, TId>
    where T : class, IAggregateRoot<TId> where TId : notnull
{
    protected override IQueryable<T> Source => Rows.AsTracking();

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
