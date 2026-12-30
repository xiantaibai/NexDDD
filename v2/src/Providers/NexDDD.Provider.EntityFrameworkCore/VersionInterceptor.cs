using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using NexDDD.Domain;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>对普通保存的跟踪实体按原始版本推进并发令牌，重试时避免重复递增。</summary>
internal static class VersionInterceptor
{
    /// <summary>复用本批已授权的跟踪条目，按原始版本计算新值，溢出时中止保存。</summary>
    /// <param name="changes">已完成归属检查和软删除转换的本批变更。</param>
    internal static void Advance(EntityEntry[] changes)
    {
        foreach (var entry in changes)
        {
            if (entry.Entity is not IHasVersion) continue;
            var version = entry.Property(nameof(IHasVersion.Version));
            if (entry.State == EntityState.Added)
                version.CurrentValue = 1L;
            else if (entry.State == EntityState.Modified)
                version.CurrentValue = checked((long)version.OriginalValue! + 1);
        }
    }
}
