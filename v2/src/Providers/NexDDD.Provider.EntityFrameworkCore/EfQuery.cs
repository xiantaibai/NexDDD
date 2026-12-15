using Microsoft.EntityFrameworkCore;
using NexDDD.Repositories;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>只从当前上下文的受限无跟踪集合构建查询。</summary>
internal sealed class EfQuery<T>(EfSession session) : ILinqQuery<T> where T : class
{
    public IQueryable<T> Query() => session.Context.Set<T>().AsNoTracking();
}

/// <summary>在数据库端执行已排序投影的分页或分段，页码从一开始。</summary>
public static class EfPaging
{
    public static async Task<Page<T>> ToPageAsync<T>(this IQueryable<T> rows, int pageNumber, int pageSize,
        CancellationToken ct = default, int maxPageSize = 500)
    {
        var offset = Offset(pageNumber, pageSize, maxPageSize);
        var total = await rows.LongCountAsync(ct);
        var items = await rows.Skip(offset).Take(pageSize).ToListAsync(ct);
        return new Page<T>(items, total);
    }

    public static async Task<Slice<T>> ToSliceAsync<T>(this IQueryable<T> rows, int pageNumber, int pageSize,
        CancellationToken ct = default, int maxPageSize = 500)
    {
        var offset = Offset(pageNumber, pageSize, maxPageSize);
        var items = await rows.Skip(offset).Take(checked(pageSize + 1)).ToListAsync(ct);
        var more = items.Count > pageSize;
        if (more)
            items.RemoveAt(pageSize);
        return new Slice<T>(items, more);
    }

    private static int Offset(int page, int size, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(page);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, maximum);
        return checked((page - 1) * size);
    }
}
