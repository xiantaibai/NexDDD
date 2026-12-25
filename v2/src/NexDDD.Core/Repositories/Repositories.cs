using System.Linq.Expressions;
using NexDDD.Domain;

namespace NexDDD.Repositories;

/// <summary>按受限的访问范围查找实体，未命中时不披露范围外数据。</summary>
/// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IReadRepository<T, TId> where T : class, IEntity<TId> where TId : notnull
{
    /// <summary>按标识查找当前访问范围内的实体，没有可见匹配时返回空值。</summary>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>可见范围内的匹配实体，无匹配时为空。</returns>
    Task<T?> FindAsync(TId id, CancellationToken ct = default);

    /// <summary>基于查找获取必需实体，未命中时抛出统一资源不存在异常，隐藏越权与不存在的差异。</summary>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>找到的可见实体，无匹配时抛出资源不存在异常。</returns>
    async Task<T> GetAsync(TId id, CancellationToken ct = default) =>
        await FindAsync(id, ct) ?? throw new EntityNotFoundException();

    /// <summary>按条件获取唯一可见实体，无匹配返回空值，多项匹配应报告查询不唯一。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>可见范围内的匹配实体，无匹配时为空。</returns>
    Task<T?> SingleOrDefaultAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    /// <summary>判断当前访问范围内是否存在满足条件的实体。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前范围内存在符合筛选条件的记录时为真。</returns>
    Task<bool> AnyAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    /// <summary>统计当前访问范围内满足条件的实体数量，使用长整型容纳较大结果。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>当前范围内符合筛选条件的记录数量。</returns>
    Task<long> CountAsync(Expression<Func<T, bool>> filter, CancellationToken ct = default);
    /// <summary>在受限范围内按条件筛选并投影结果，避免为了简单查询声明专用仓储。</summary>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="select">由提供程序翻译执行的结果投影表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="R">业务处理返回的结果类型。</typeparam>
    /// <returns>由匹配的可见实体投影得到的只读结果集合。</returns>
    Task<IReadOnlyList<R>> ListAsync<R>(Expression<Func<T, bool>> filter, Expression<Func<T, R>> select,
        CancellationToken ct = default);
}

/// <summary>加载并维护聚合，登记的修改由外部工作单元保存。</summary>
/// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
/// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
public interface IRepository<T, TId> : IReadRepository<T, TId> where T : class, IAggregateRoot<TId> where TId : notnull
{
    /// <summary>登记新聚合等待工作单元保存，调用方须在构造时已分配标识，不在此独立提交。</summary>
    /// <param name="entity">待检查或登记的实体类型或实例。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <returns>表示本次异步处理完成的任务。</returns>
    Task AddAsync(T entity, CancellationToken ct = default);
    /// <summary>显式登记聚合修改意图，可传入预期版本执行并发检查，最终写入由工作单元协调。</summary>
    /// <param name="entity">待检查或登记的实体类型或实例。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    void Update(T entity, long? expectedVersion = null);
    /// <summary>登记聚合删除意图，可检查预期版本，物理或逻辑删除由实体能力及提供程序决定。</summary>
    /// <param name="entity">待检查或登记的实体类型或实例。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    void Remove(T entity, long? expectedVersion = null);
}

/// <summary>区分未找到资源与基础设施异常，隐藏不存在和越权之间的差异。</summary>
public sealed class EntityNotFoundException() : Exception("找不到指定的资源。");

/// <summary>组合仓储操作，保持逐实体写入及普通领域事件语义。</summary>
public static class RepositoryExtensions
{
    /// <summary>查询当前可访问范围内是否存在任意实体，不扩大仓储原有过滤范围。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>当前范围内至少存在一条可见记录时为真。</returns>
    public static Task<bool> AnyAsync<T, TId>(this IReadRepository<T, TId> repository,
        CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.AnyAsync(_ => true, ct);

    /// <summary>统计当前可访问范围内的全部实体，复用仓储的条件计数入口。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>当前访问范围内的可见记录总数。</returns>
    public static Task<long> CountAsync<T, TId>(this IReadRepository<T, TId> repository,
        CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.CountAsync(_ => true, ct);

    /// <summary>按条件读取实体列表，使用恒等投影复用通用查询入口。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="filter">用于限定可访问目标的筛选表达式。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>符合筛选条件的可见实体集合。</returns>
    public static Task<IReadOnlyList<T>> ListAsync<T, TId>(this IReadRepository<T, TId> repository,
        Expression<Func<T, bool>> filter, CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull =>
        repository.ListAsync(filter, row => row, ct);

    /// <summary>去重请求标识后读取匹配实体，未命中的标识不补空值，也不保证请求顺序。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="ids">请求操作的实体标识集合。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>实际匹配的可见实体集合，不保证与输入标识顺序一致。</returns>
    public static Task<IReadOnlyList<T>> FindManyAsync<T, TId>(this IReadRepository<T, TId> repository,
        IEnumerable<TId> ids, CancellationToken ct = default) where T : class, IEntity<TId> where TId : notnull
    {
        var keys = ids.Distinct().ToArray();
        return repository.ListAsync(x => keys.Contains(x.Id), x => x, ct);
    }

    /// <summary>顺序登记多个新聚合，保留逐实体检查和事件语义，不隐式保存或开启事务。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="items">待逐项登记的聚合集合，此入口不隐式提交。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public static async Task AddRangeAsync<T, TId>(this IRepository<T, TId> repository,
        IEnumerable<T> items, CancellationToken ct = default) where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            await repository.AddAsync(item, ct);
    }

    /// <summary>逐项登记聚合更新，保留普通仓储语义，不等同于立即执行的集合更新。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="items">待逐项登记的聚合集合，此入口不隐式提交。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    public static void UpdateRange<T, TId>(this IRepository<T, TId> repository, IEnumerable<T> items)
        where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            repository.Update(item);
    }

    /// <summary>逐项登记聚合删除，保留普通仓储语义，最终保存由外部工作单元负责。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="items">待逐项登记的聚合集合，此入口不隐式提交。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    public static void RemoveRange<T, TId>(this IRepository<T, TId> repository, IEnumerable<T> items)
        where T : class, IAggregateRoot<TId> where TId : notnull
    {
        foreach (var item in items)
            repository.Remove(item);
    }

    /// <summary>先加载可见聚合，再以可选预期版本登记删除，未找到时报告统一资源不存在异常。</summary>
    /// <param name="repository">已经应用访问范围的仓储入口。</param>
    /// <param name="id">调用方显式传入的稳定标识。</param>
    /// <param name="expectedVersion">可选预期并发版本，由提供程序与持久化状态比较。</param>
    /// <param name="ct">调用方的取消信号，向后续异步步骤传递。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TId">实体或生成标识的类型，不能为空。</typeparam>
    /// <returns>表示本次异步处理完成的任务。</returns>
    public static async Task RemoveByIdAsync<T, TId>(this IRepository<T, TId> repository,
        TId id, long? expectedVersion = null, CancellationToken ct = default)
        where T : class, IAggregateRoot<TId> where TId : notnull =>
        repository.Remove(await repository.GetAsync(id, ct), expectedVersion);
}
