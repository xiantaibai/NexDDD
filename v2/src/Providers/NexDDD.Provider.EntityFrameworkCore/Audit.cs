using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
internal sealed class AuditInterceptor(ICurrentContext current, TimeProvider clock) : SaveChangesInterceptor
{
    internal static string ActorName(Actor actor) => actor.Id is null ? actor.Kind.ToString() : $"{actor.Kind}/{actor.Id}";

    private void Capture(DbContext? context)
    {
        if (context is null) return;
        var now = clock.GetUtcNow().ToUniversalTime();
        var actor = ActorName(current.Actor);
        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State is
                     EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray())
        {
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

    private static object? Limit(object? value) => value switch
    {
        string text when text.Length > 256 => "[超长已省略]",
        null or string or int or long or bool or short or decimal or Guid or DateTimeOffset or DateOnly => value,
        _ => "[已隐藏]"
    };

    internal static void Bulk<T>(EfSession session, string action, int affected)
    {
        if (affected == 0 || session.Context.Model.FindEntityType(typeof(T))?[AuditMapping.Fields] is null) return;
        var context = session.Services.GetRequiredService<ICurrentContext>();
        var utc = session.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime();
        session.Context.Add(new AuditEntry(Guid.NewGuid(), typeof(T).Name, action, null, context.Tenant.Id,
            ActorName(context.Actor), context.TraceId, utc, "{}", affected));
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    {
        Capture(data.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken ct = default) => ValueTask.FromResult(SavingChanges(data, result));
}
