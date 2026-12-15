using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NexDDD.Domain;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在同一事务执行关系型集合写入，保留全局过滤器并保护归属、审计和版本字段。</summary>
internal sealed class EfBulkRepository<T, TId>(EfSession session, IUnitOfWorkManager manager) : IBulkRepository<T, TId>
    where T : class, IAggregateRoot<TId> where TId : notnull
{
    private static readonly bool Versioned = typeof(IHasVersion).IsAssignableFrom(typeof(T));
    private DbContext Context => session.Context;

    public Task<int> UpdateByIdsAsync<TValue>(IEnumerable<TId> ids, Expression<Func<T, TValue>> property,
        TValue value, long? expectedVersion = null, CancellationToken ct = default) =>
        ByIds(ids, expectedVersion, "BulkUpdate", q => Update(q, property, value, ct), ct);

    public Task<int> UpdateWhereAsync<TValue>(Expression<Func<T, bool>> filter, Expression<Func<T, TValue>> property,
        TValue value, long? expectedVersion = null, CancellationToken ct = default) =>
        Execute(filter, expectedVersion, null, "BulkUpdate", q => Update(q, property, value, ct), ct);

    public Task<int> DeleteByIdsAsync(IEnumerable<TId> ids, long? expectedVersion = null, CancellationToken ct = default) =>
        ByIds(ids, expectedVersion, "BulkDelete", q => Delete(q, ct), ct);

    public Task<int> DeleteWhereAsync(Expression<Func<T, bool>> filter, long? expectedVersion = null,
        CancellationToken ct = default) =>
        Execute(filter, expectedVersion, null, "BulkDelete", q => Delete(q, ct), ct);

    private Task<int> ByIds(IEnumerable<TId> ids, long? version, string action, Func<IQueryable<T>, Task<int>> operation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keys = ids.Distinct().ToArray();
        return keys.Length == 0 ? Task.FromResult(0)
            : Execute(x => keys.Contains(x.Id), version, keys.Length, action, operation, ct);
    }

    private async Task<int> Execute(Expression<Func<T, bool>> filter, long? version, int? count, string action,
        Func<IQueryable<T>, Task<int>> operation, CancellationToken ct)
    {
        var current = manager.Current;
        if (current is null && Context.ChangeTracker.HasChanges())
            throw new InvalidOperationException("有待保存的普通变更时请显式开启工作单元。");
        if (current?.IsRollbackOnly == true)
            throw new RollbackOnlyException(null);
        await using var owned = current is null ? await manager.BeginAsync(ct) : null;
        var unit = current ?? owned!;
        try
        {
            var query = session.Restrict<T>(write: true).Where(filter);
            if (version.HasValue)
            {
                if (!Versioned)
                    throw new InvalidOperationException("实体未声明并发版本。");
                query = query.Where(x => EF.Property<long>(x, "Version") == version.Value);
            }

            var tracked = Context.ChangeTracker.Entries<T>().Select(e => e.Entity.Id).ToArray();
            if (tracked.Length > 0 && await query.AnyAsync(x => tracked.Contains(x.Id), ct))
                throw new InvalidOperationException("批量操作目标已被跟踪，请使用独立作用域。");

            var affected = await operation(query);
            if (count.HasValue && affected != count.Value)
                throw new BulkWriteException();
            AuditInterceptor.Bulk<T>(session, action, affected);
            if (owned is not null)
                await owned.CompleteAsync(ct);
            return affected;
        }
        catch (Exception ex)
        {
            unit.MarkRollbackOnly(ex);
            throw;
        }
    }

    private Task<int> Update<TValue>(IQueryable<T> query, Expression<Func<T, TValue>> property,
        TValue value, CancellationToken ct)
    {
        if (property.Body is not MemberExpression member || member.Expression != property.Parameters[0] ||
            Context.Model.FindEntityType(typeof(T))?.FindProperty(member.Member.Name) is not { } field ||
            field.IsKey() || field.IsForeignKey() || field.IsConcurrencyToken || field.ValueGenerated != ValueGenerated.Never ||
            field.Name is "TenantId" or "Version" or "IsDeleted" or "CreatedAt" or "CreatedBy" or "ModifiedAt" or "ModifiedBy")
            throw new ArgumentException("只允许批量更新直接映射的普通业务字段。", nameof(property));
        return query.ExecuteUpdateAsync(set =>
        {
            set.SetProperty(property, value);
            Stamp(set);
            if (Versioned)
                set.SetProperty(x => EF.Property<long>(x, "Version"), x => EF.Property<long>(x, "Version") + 1);
        }, ct);
    }

    private void Stamp(Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<T> set)
    {
        if (!typeof(IModificationAudited).IsAssignableFrom(typeof(T))) return;
        var utc = session.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime();
        var actor = AuditInterceptor.ActorName(session.Services.GetRequiredService<ICurrentContext>().Actor);
        set.SetProperty(x => EF.Property<DateTimeOffset?>(x, "ModifiedAt"), (DateTimeOffset?)utc);
        set.SetProperty(x => EF.Property<string?>(x, "ModifiedBy"), actor);
    }

    private Task<int> Delete(IQueryable<T> query, CancellationToken ct)
    {
        if (!typeof(ISoftDelete).IsAssignableFrom(typeof(T)))
            return query.ExecuteDeleteAsync(ct);
        return query.ExecuteUpdateAsync(set =>
        {
            set.SetProperty(x => EF.Property<bool>(x, "IsDeleted"), true);
            Stamp(set);
            if (Versioned)
                set.SetProperty(x => EF.Property<long>(x, "Version"), x => EF.Property<long>(x, "Version") + 1);
        }, ct);
    }
}
