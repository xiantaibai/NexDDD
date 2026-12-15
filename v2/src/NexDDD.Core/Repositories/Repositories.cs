using System.Linq.Expressions;
using NexDDD.Domain;

namespace NexDDD.Repositories;

/// <summary>按受限的访问范围查找实体，未命中时不披露范围外数据。</summary>
public interface IReadRepository<T, TId> where T : class, IEntity<TId> where TId : notnull
{
    Task<T?> FindAsync(TId id, CancellationToken ct = default);

    async Task<T> GetAsync(TId id, CancellationToken ct = default) =>
        await FindAsync(id, ct) ?? throw new EntityNotFoundException();

    Task<T?> SingleOrDefaultAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    Task<bool> AnyAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    Task<long> CountAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    Task<IReadOnlyList<R>> ListAsync<R>(Expression<Func<T, bool>> filter, Expression<Func<T, R>> select,
        CancellationToken ct = default);
}

/// <summary>加载并维护聚合，登记的修改由外部工作单元保存。</summary>
public interface IRepository<T, TId> : IReadRepository<T, TId> where T : class, IAggregateRoot<TId> where TId : notnull
{
    Task AddAsync(T entity, CancellationToken ct = default);
    void Update(T entity, long? expectedVersion = null);
    void Remove(T entity, long? expectedVersion = null);
}

/// <summary>区分未找到资源与基础设施异常，隐藏不存在和越权之间的差异。</summary>
public sealed class EntityNotFoundException() : Exception("找不到指定的资源。");

/// <summary>组合仓储操作，保持逐实体写入及普通领域事件语义。</summary>
public static class RepositoryExtensions
{
    public static Task<bool> AnyAsync<T, TId>(this IReadRepository<T, TId> repository,
        CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.AnyAsync(_ => true, ct);

    public static Task<long> CountAsync<T, TId>(this IReadRepository<T, TId> repository,
        CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.CountAsync(_ => true, ct);

    public static Task<IReadOnlyList<T>> ListAsync<T, TId>(this IReadRepository<T, TId> repository,
        Expression<Func<T, bool>> filter, CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.ListAsync(filter, row => row, ct);

    public static Task<IReadOnlyList<T>> FindManyAsync<T, TId>(this IReadRepository<T, TId> repository,
        IEnumerable<TId> ids, CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull
    {
        var keys = ids.Distinct().ToArray();
        return repository.ListAsync(x => keys.Contains(x.Id), x => x, ct);
    }

    public static async Task AddRangeAsync<T, TId>(this IRepository<T, TId> repository,
        IEnumerable<T> items, CancellationToken ct = default) where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            await repository.AddAsync(item, ct);
    }

    public static void UpdateRange<T, TId>(this IRepository<T, TId> repository, IEnumerable<T> items)
        where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            repository.Update(item);
    }

    public static void RemoveRange<T, TId>(this IRepository<T, TId> repository, IEnumerable<T> items)
        where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            repository.Remove(item);
    }

    public static async Task RemoveByIdAsync<T, TId>(this IRepository<T, TId> repository,
        TId id, long? expectedVersion = null, CancellationToken ct = default)
        where T : class, IAggregateRoot<TId> where TId : notnull =>
        repository.Remove(await repository.GetAsync(id, ct), expectedVersion);
}
