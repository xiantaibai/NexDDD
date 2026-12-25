using System.Linq.Expressions;
using NexDDD.Domain;

namespace NexDDD.Repositories;

/// <summary>提供立即执行的集合写入，明确的标识列表要求全部匹配，条件操作只修改可访问的行。</summary>
/// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IBulkRepository<T, TId> where T : class, IAggregateRoot<TId> where TId : notnull
{
    /// <summary>立即更新明确标识集合的指定字段，要求全部目标匹配范围及版本，不自动产生领域事件。</summary>
    /// <param name="ids">请求操作的实体标识集合。</param>
    /// <param name="property">指向允许批量修改字段的表达式。</param>
    /// <param name="value">待写入或递归检查的当前值。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="TValue">批量更新字段的值类型。</typeparam>
    /// <returns>实际更新行数，目标未全部匹配时抛出批量写入异常。</returns>
    Task<int> UpdateByIdsAsync<TValue>(IEnumerable<TId> ids, Expression<Func<T, TValue>> property, TValue value,
        long? expectedVersion = null, CancellationToken ct = default);
    /// <summary>立即更新满足可访问范围和条件的记录，返回影响行数，不自动产生领域事件。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="property">指向允许批量修改字段的表达式。</param>
    /// <param name="value">待写入或递归检查的当前值。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="TValue">批量更新字段的值类型。</typeparam>
    /// <returns>当前可访问范围内实际更新的行数。</returns>
    Task<int> UpdateWhereAsync<TValue>(Expression<Func<T, bool>> filter, Expression<Func<T, TValue>> property,
        TValue value, long? expectedVersion = null, CancellationToken ct = default);
    /// <summary>立即删除明确标识集合，全部目标必须匹配权限和预期版本，任一缺失使整体操作失败。</summary>
    /// <param name="ids">请求操作的实体标识集合。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>实际删除行数，目标未全部匹配时抛出批量写入异常。</returns>
    Task<int> DeleteByIdsAsync(IEnumerable<TId> ids, long? expectedVersion = null, CancellationToken ct = default);
    /// <summary>立即删除可访问范围内满足条件的记录，返回影响行数，删除方式由实体能力及提供程序决定。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前可访问范围内实际删除的行数。</returns>
    Task<int> DeleteWhereAsync(Expression<Func<T, bool>> filter, long? expectedVersion = null,
        CancellationToken ct = default);
}

/// <summary>批量操作无法覆盖全部请求行，不泄露不存在、越权或版本冲突的具体标识。</summary>
public sealed class BulkWriteException() : Exception("批量操作未能匹配所有目标。");
