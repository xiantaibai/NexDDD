using System.Linq.Expressions;

namespace NexDDD.Repositories;

/// <summary>供具备 LINQ 能力的只读提供程序复用受限查询。</summary>
/// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
public interface ILinqQuery<T> where T : class
{
    /// <summary>提供已应用访问约束的查询根，后续表达式由具备翻译能力的提供程序执行。</summary>
    /// <returns>保留表达式树的受限查询，尚未执行数据库读取。</returns>
    IQueryable<T> Query();
}

/// <summary>返回当前页与应用相同筛选条件后的总数。</summary>
/// <param name="Items">当前页或分段返回的只读数据集合。</param>
/// <param name="Total">满足相同筛选条件的记录总数。</param>
/// <typeparam name="T">当前页的数据项类型，可以是查询投影。</typeparam>
public sealed record Page<T>(IReadOnlyList<T> Items, long Total);

/// <summary>返回当前段并指明是否存在下一段，避免总量查询。</summary>
/// <param name="Items">当前页或分段返回的只读数据集合。</param>
/// <param name="HasMore">本段之后是否仍有可读取数据。</param>
/// <typeparam name="T">当前分段的数据项类型，可以是查询投影。</typeparam>
public sealed record Slice<T>(IReadOnlyList<T> Items, bool HasMore);

/// <summary>用表达式树组合可翻译的筛选条件和限定字段排序。</summary>
public static class QueryExtensions
{
    /// <summary>仅在条件为真时附加筛选，便于组合可选查询条件而保留表达式树。</summary>
    /// <param name="source">已应用访问约束的查询源。</param>
    /// <param name="condition">是否启用当前可选筛选条件。</param>
    /// <param name="predicate">条件为真时附加的筛选表达式。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <returns>保留表达式树的受限查询，尚未执行数据库读取。</returns>
    public static IQueryable<T> WhereIf<T>(this IQueryable<T> source, bool condition,
        Expression<Func<T, bool>> predicate) => condition ? source.Where(predicate) : source;

    /// <summary>按包含起点、不包含终点的时间区间过滤，先将边界转换为 UTC，起点不早于终点时拒绝。</summary>
    /// <param name="source">已应用访问约束的查询源。</param>
    /// <param name="field">被筛选的时间字段表达式或白名单排序字段名。</param>
    /// <param name="from">包含的区间起点，按 UTC 进行比较。</param>
    /// <param name="until">不包含的区间终点，必须晚于起点。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <returns>保留表达式树的受限查询，尚未执行数据库读取。</returns>
    public static IQueryable<T> WhereInPeriod<T>(this IQueryable<T> source, Expression<Func<T, DateTimeOffset>> field,
        DateTimeOffset from, DateTimeOffset until)
    {
        if (from >= until) throw new ArgumentOutOfRangeException(nameof(until));
        var start = from.ToUniversalTime();
        var end = until.ToUniversalTime();
        Expression<Func<DateTimeOffset, bool>> range = value => value >= start && value < end;
        var body = new ReplaceParameter(range.Parameters[0], field.Body).Visit(range.Body);
        return source.Where(Expression.Lambda<Func<T, bool>>(body, field.Parameters));
    }

    /// <summary>按逻辑与逐项附加筛选，空条件集合保留原查询。</summary>
    /// <param name="source">已应用访问约束的查询源。</param>
    /// <param name="filters">需要按逻辑与或逻辑或组合的筛选表达式集合。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <returns>保留表达式树的受限查询，尚未执行数据库读取。</returns>
    public static IQueryable<T> WhereAll<T>(this IQueryable<T> source, params Expression<Func<T, bool>>[] filters)
        => filters.Aggregate(source, (query, filter) => query.Where(filter));

    /// <summary>将筛选参数统一后按短路逻辑或组合；空条件集合返回不匹配任何记录的查询。</summary>
    /// <param name="source">已应用访问约束的查询源。</param>
    /// <param name="filters">需要按逻辑与或逻辑或组合的筛选表达式集合。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <returns>保留表达式树的受限查询，尚未执行数据库读取。</returns>
    public static IQueryable<T> WhereAny<T>(this IQueryable<T> source, params Expression<Func<T, bool>>[] filters)
    {
        if (filters.Length == 0)
            return source.Where(_ => false);
        var parameter = Expression.Parameter(typeof(T), "entity");
        // 统一参数引用后直接组合表达式树，避免引入提供程序无法翻译的本地委托调用。
        var body = filters.Select(filter =>
                new ReplaceParameter(filter.Parameters[0], parameter).Visit(filter.Body)!)
            .Aggregate(Expression.OrElse);
        return source.Where(Expression.Lambda<Func<T, bool>>(body, parameter));
    }

    /// <summary>只接受白名单中的排序字段，并追加唯一键排序以保持分页结果稳定。</summary>
    /// <param name="source">已应用访问约束的查询源。</param>
    /// <param name="field">被筛选的时间字段表达式或白名单排序字段名。</param>
    /// <param name="orders">宿主明确允许的排序字段及对应表达式工厂。</param>
    /// <param name="uniqueKey">用于稳定同值记录顺序的唯一键表达式。</param>
    /// <typeparam name="T">当前仓储或查询操作的实体类型。</typeparam>
    /// <typeparam name="TKey">用于稳定排序的唯一键类型。</typeparam>
    /// <returns>先按白名单字段、再按唯一键稳定排序的查询。</returns>
    public static IOrderedQueryable<T> OrderByAllowed<T, TKey>(this IQueryable<T> source, string field,
        IReadOnlyDictionary<string, Func<IQueryable<T>, IOrderedQueryable<T>>> orders,
        Expression<Func<T, TKey>> uniqueKey)
    {
        if (!orders.TryGetValue(field, out var order))
            throw new ArgumentException("排序字段不在允许范围内。", nameof(field));
        return order(source).ThenBy(uniqueKey);
    }

    /// <summary>将不同筛选表达式中引用的根参数绑定到同一个实例。</summary>
    /// <param name="from">需要替换的原始参数表达式实例。</param>
    /// <param name="to">用于替换原参数的表达式节点。</param>
    private sealed class ReplaceParameter(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        /// <summary>只替换与目标参数相同的表达式节点，其余节点保持原样以便继续翻译。</summary>
        /// <param name="node">当前访问到的参数表达式节点。</param>
        /// <returns>目标参数的替代节点，或未匹配时的原节点。</returns>
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
