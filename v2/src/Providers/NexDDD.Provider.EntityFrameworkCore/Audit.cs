using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.Domain;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>将选定实体的最小变更凭证写入同一个业务库，批量写入只记录总数。</summary>
public sealed record AuditEntry(Guid Id, string Entity, string Action, string? ResourceId, long? TenantId,
    string Actor, string? TraceId, DateTimeOffset OccurredAt, string Changes, int Affected);

/// <summary>在模型中逐个声明关键审计实体和允许记录的字段，其余字段默认排除。</summary>
public static class AuditMapping
{
    internal const string Fields = "NexDDD:AuditedFields";

    public static ModelBuilder AuditChanges<T>(this ModelBuilder model, params string[] fields) where T : class
    {
        if (typeof(T) == typeof(AuditEntry) || fields.Length > 32 || fields.Any(name =>
                string.IsNullOrWhiteSpace(name) || model.Entity<T>().Metadata.FindProperty(name) is null ||
                new[] { "Password", "Secret", "Token", "Credential", "ConnectionString", "PrivateKey" }
                    .Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("关键审计最多允许 32 个显式映射且非敏感的字段。");
        model.Entity<T>().HasAnnotation(Fields, string.Join(',', fields.Distinct()));
        model.Entity<AuditEntry>().ToTable("NexAudit").Property(x => x.Id).ValueGeneratedNever();
        return model;
    }
}

/// <summary>维护审计能力字段，并在每次保存时加入关键凭证，任一写入失败由事务整体回滚。</summary>
/// <param name="current">当前已验证的主体、租户和调用链。</param>
/// <param name="clock">供非业务发生时间的审计字段使用的时钟。</param>
internal sealed class AuditInterceptor(ICurrentContext current, TimeProvider clock)
{
    /// <summary>生成供批量和逐条审计共用的主体标识。</summary>
    /// <param name="actor">本次调用的可信主体。</param>
    /// <returns>主体类型和可用的主体编号。</returns>
    internal static string ActorName(Actor actor) => actor.Id is null ? actor.Kind.ToString() : $"{actor.Kind}/{actor.Id}";

    /// <summary>在版本推进后补充审计字段并将凭证登记到同一上下文，标识无效时拒绝保存。</summary>
    /// <param name="context">持有当前写入事务的业务上下文。</param>
    /// <param name="entries">本批次跟踪快照，新增的审计凭证不参与递归审计。</param>
    internal void Capture(DbContext context, EntityEntry[] entries)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var actor = ActorName(current.Actor);
        foreach (var entry in entries)
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached) continue;
            if (entry.Entity is ICreationAudited)
            {
                if (entry.State == EntityState.Added)
                {
                    entry.Property("CreatedAt").CurrentValue = now;
                    entry.Property("CreatedBy").CurrentValue = actor;
                }
                else if (entry.State == EntityState.Modified)
                {
                    entry.Property("CreatedAt").IsModified = false;
                    entry.Property("CreatedBy").IsModified = false;
                }
            }
            if (entry.Entity is IModificationAudited && entry.State != EntityState.Deleted)
            {
                entry.Property("ModifiedAt").CurrentValue = entry.State == EntityState.Added ? null : now;
                entry.Property("ModifiedBy").CurrentValue = entry.State == EntityState.Added ? null : actor;
            }
            if (entry.Metadata[AuditMapping.Fields] is not string names) continue;
            var changes = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var field = entry.Property(name);
                if (entry.State == EntityState.Modified && !field.IsModified) continue;
                changes.Add(name, new
                {
                    Before = entry.State == EntityState.Added ? null : Limit(field.OriginalValue),
                    After = entry.State == EntityState.Deleted ? null : Limit(field.CurrentValue)
                });
            }
            var id = entry.Metadata.FindPrimaryKey()?.Properties.SingleOrDefault();
            if (id is null || entry.Property(id.Name).IsTemporary)
                throw new InvalidOperationException("关键审计要求在保存前确定单一业务标识。");
            var time = entry is { State: EntityState.Added, Entity: IHasOccurrenceTime fact }
                ? fact.OccurredAt.ToUniversalTime() : now;
            context.Add(new AuditEntry(Guid.NewGuid(), entry.Metadata.ClrType.Name, entry.State.ToString(),
                Convert.ToString(entry.Property(id.Name).CurrentValue, System.Globalization.CultureInfo.InvariantCulture),
                current.Tenant.Id, actor, current.TraceId, time, JsonSerializer.Serialize(changes), 1));
        }
    }

    /// <summary>控制审计载荷大小并隐藏未允许的值类型。</summary>
    /// <param name="value">字段原值或新值。</param>
    /// <returns>允许持久化的值或省略标记。</returns>
    private static object? Limit(object? value) => value switch
    {
        string text when text.Length > 256 => "[超长已省略]",
        null or string or int or long or bool or short or decimal or Guid or DateTimeOffset or DateOnly => value,
        _ => "[已隐藏]"
    };

    /// <summary>为启用审计且实际命中记录的批量操作追加汇总凭证。</summary>
    /// <typeparam name="T">业务实体映射类型。</typeparam>
    /// <param name="session">当前事务所属的会话。</param>
    /// <param name="action">批量操作名称。</param>
    /// <param name="affected">数据库返回的命中数量。</param>
    internal static void Bulk<T>(EfSession session, string action, int affected)
    {
        if (affected == 0 || session.Context.Model.FindEntityType(typeof(T))?[AuditMapping.Fields] is null) return;
        var context = session.Services.GetRequiredService<ICurrentContext>();
        var utc = session.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime();
        session.Context.Add(new AuditEntry(Guid.NewGuid(), typeof(T).Name, action, null, context.Tenant.Id,
            ActorName(context.Actor), context.TraceId, utc, "{}", affected));
    }
}
