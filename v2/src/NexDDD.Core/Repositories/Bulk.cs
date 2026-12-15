using System.Linq.Expressions;
using NexDDD.Domain;

namespace NexDDD.Repositories;

/// <summary>提供立即执行的集合写入，明确的标识列表要求全部匹配，条件操作只修改可访问的行。</summary>
public interface IBulkRepository<T, TId> where T : class, IAggregateRoot<TId> where TId : notnull
{
    Task<int> UpdateByIdsAsync<TValue>(IEnumerable<TId> ids, Expression<Func<T, TValue>> property, TValue value,
        long? expectedVersion = null, CancellationToken ct = default);
    Task<int> UpdateWhereAsync<TValue>(Expression<Func<T, bool>> filter, Expression<Func<T, TValue>> property,
        TValue value, long? expectedVersion = null, CancellationToken ct = default);
    Task<int> DeleteByIdsAsync(IEnumerable<TId> ids, long? expectedVersion = null, CancellationToken ct = default);
    Task<int> DeleteWhereAsync(Expression<Func<T, bool>> filter, long? expectedVersion = null,
        CancellationToken ct = default);
}

/// <summary>批量操作无法覆盖全部请求行，不泄露不存在、越权或版本冲突的具体标识。</summary>
public sealed class BulkWriteException() : Exception("批量操作未能匹配所有目标。");
