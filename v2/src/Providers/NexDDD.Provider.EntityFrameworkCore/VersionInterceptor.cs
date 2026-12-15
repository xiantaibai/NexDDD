using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NexDDD.Domain;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>对普通保存的跟踪实体按原始版本推进并发令牌，重试时避免重复递增。</summary>
internal sealed class VersionInterceptor : SaveChangesInterceptor
{
    private static void Advance(DbContext? context)
    {
        if (context is null)
            return;
        foreach (var entry in context.ChangeTracker.Entries<IHasVersion>())
        {
            var version = entry.Property(nameof(IHasVersion.Version));
            if (entry.State == EntityState.Added)
                version.CurrentValue = 1L;
            else if (entry.State == EntityState.Modified)
                version.CurrentValue = checked((long)version.OriginalValue! + 1);
        }
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    {
        Advance(data.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken ct = default)
    {
        Advance(data.Context);
        return ValueTask.FromResult(result);
    }
}
