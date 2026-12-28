using Microsoft.EntityFrameworkCore;
using NexDDD.Repositories;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>只从当前上下文的受限无跟踪集合构建查询。</summary>
internal sealed class EfQuery<T>(EfSession session) : ILinqQuery<T> where T : class
{
    /// <summary>保留当前作用域的数据权限和租户限制，返回适合投影的无跟踪查询。</summary>
    public IQueryable<T> Query() => session.Restrict<T>().AsNoTracking();
}

/// <summary>在数据库端执行已排序投影的分页或分段，页码从一开始。</summary>
public static class EfPaging
{
    /// <summary>先统计再查询指定页，返回记录与总数。取消会传递到数据库，页码或大小越界及偏移溢出时在执行前失败。</summary>
    /// <typeparam name="T">服务端投影的元素类型。</typeparam>
    /// <param name="rows">已按稳定唯一顺序排序的查询。</param>
    /// <param name="pageNumber">从 1 开始的页码，默认第一页。</param>
    /// <param name="pageSize">每页记录数，默认 20，必须为正数且不超过上限。</param>
    /// <param name="ct">请求取消令牌。</param>
    /// <param name="maxPageSize">由服务端决定的单页上限，默认 500。</param>
    /// <returns>当页记录及匹配总数。</returns>
    public static async Task<Page<T>> ToPageAsync<T>(this IQueryable<T> rows, int pageNumber = 1, int pageSize = 20,
        CancellationToken ct = default, int maxPageSize = 500)
    {
        var offset = Offset(pageNumber, pageSize, maxPageSize);
        var total = await rows.LongCountAsync(ct);
        var items = await rows.Skip(offset).Take(pageSize).ToListAsync(ct);
        return new Page<T>(items, total);
    }

    /// <summary>多取一行判断是否还有下一段，返回记录和继续标志。取消会传递到数据库，页码或大小越界及偏移溢出时在执行前失败。</summary>
    /// <typeparam name="T">服务端投影的元素类型。</typeparam>
    /// <param name="rows">已按稳定唯一顺序排序的查询。</param>
    /// <param name="pageNumber">从 1 开始的页码，默认第一页。</param>
    /// <param name="pageSize">每页记录数，默认 20，必须为正数且不超过上限。</param>
    /// <param name="ct">请求取消令牌。</param>
    /// <param name="maxPageSize">由服务端决定的单页上限，默认 500。</param>
    /// <returns>当前段及后续记录存在标记。</returns>
    public static async Task<Slice<T>> ToSliceAsync<T>(this IQueryable<T> rows, int pageNumber = 1, int pageSize = 20,
        CancellationToken ct = default, int maxPageSize = 500)
    {
        var offset = Offset(pageNumber, pageSize, maxPageSize);
        var items = await rows.Skip(offset).Take(checked(pageSize + 1)).ToListAsync(ct);
        var more = items.Count > pageSize;
        if (more)
            items.RemoveAt(pageSize);
        return new Slice<T>(items, more);
    }

    /// <summary>校验服务端上限和正整数参数，返回跳过的行数，计算溢出时拒绝查询。</summary>
    private static int Offset(int page, int size, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(page);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, maximum);
        return checked((page - 1) * size);
    }
}
