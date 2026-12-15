using System.Linq.Expressions;

namespace NexDDD.Repositories;

/// <summary>供具备 LINQ 能力的只读提供程序复用受限查询。</summary>
public interface ILinqQuery<T> where T : class
{
    IQueryable<T> Query();
}

/// <summary>返回当前页与应用相同筛选条件后的总数。</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, long Total);

/// <summary>返回当前段并指明是否存在下一段，避免总量查询。</summary>
public sealed record Slice<T>(IReadOnlyList<T> Items, bool HasMore);

/// <summary>用表达式树组合可翻译的筛选条件和限定字段排序。</summary>
public static class QueryExtensions
{
    public static IQueryable<T> WhereIf<T>(this IQueryable<T> source, bool condition,
        Expression<Func<T, bool>> predicate) => condition ? source.Where(predicate) : source;

    /// <summary>按包含起点、不包含终点的区间过滤时间点，先将两个边界转换为 UTC。</summary>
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

    public static IQueryable<T> WhereAll<T>(this IQueryable<T> source, params Expression<Func<T, bool>>[] filters)
        => filters.Aggregate(source, (query, filter) => query.Where(filter));

    public static IQueryable<T> WhereAny<T>(this IQueryable<T> source, params Expression<Func<T, bool>>[] filters)
    {
        if (filters.Length == 0)
            return source.Where(_ => false);
        var parameter = Expression.Parameter(typeof(T), "entity");
        var body = filters.Select(filter =>
                new ReplaceParameter(filter.Parameters[0], parameter).Visit(filter.Body)!)
            .Aggregate(Expression.OrElse);
        return source.Where(Expression.Lambda<Func<T, bool>>(body, parameter));
    }

    public static IOrderedQueryable<T> OrderByAllowed<T, TKey>(this IQueryable<T> source, string field,
        IReadOnlyDictionary<string, Func<IQueryable<T>, IOrderedQueryable<T>>> orders,
        Expression<Func<T, TKey>> uniqueKey)
    {
        if (!orders.TryGetValue(field, out var order))
            throw new ArgumentException("排序字段不在允许范围内。", nameof(field));
        return order(source).ThenBy(uniqueKey);
    }

    /// <summary>将不同筛选表达式中引用的根参数绑定到同一个实例。</summary>
    private sealed class ReplaceParameter(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
