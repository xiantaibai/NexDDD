using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.UnitOfWork;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>以独立短事务占位，并在业务事务内核对执行者后登记完成。</summary>
/// <param name="session">持有业务写入事务的会话。</param>
/// <param name="scopes">为占位、检查和清理创建独立作用域。</param>
/// <param name="clock">统一判断占位与回执是否过期。</param>
/// <param name="manager">失去所有权时负责否决当前事务。</param>
/// <param name="insert">宿主显式启用的 PostgreSQL 首次占位实现。</param>
[StoreTransaction(true)]
internal sealed class DatabaseIdempotency(EfSession session, IServiceScopeFactory scopes, TimeProvider clock,
    IUnitOfWorkManager manager, PostgreSqlClaimInsert? insert = null)
    : IIdempotencyStore, IIdempotencyRecovery
{
    /// <summary>完成记录必须与业务写入一起提交。</summary>
    public bool Transactional => true;

    /// <summary>使用独立上下文申请执行权。已有记录须核对指纹，接管时用原始快照做条件更新。</summary>
    /// <param name="claim">本次请求生成的占位记录。</param>
    /// <param name="allowTakeover">是否允许接管已过期的处理中记录。</param>
    /// <param name="ct">申请过程的取消信号。</param>
    /// <returns>取得所有权或重复请求的判定结果，无法确认写入时保留数据库错误。</returns>
    public async Task<ClaimStatus> ClaimAsync(ExecutionRecord claim, bool allowTakeover, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        if (insert != null && await insert.TryInsertAsync(db, claim, ct))
            return ClaimStatus.Acquired;

        var records = db.Set<ExecutionRecord>();
        var current = await records.AsNoTracking().SingleOrDefaultAsync(x => x.Key == claim.Key, ct);
        if (current is null)
        {
            db.Add(claim);
            try
            {
                await db.SaveChangesAsync(ct);
                return ClaimStatus.Acquired;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                current = await records.AsNoTracking().SingleOrDefaultAsync(x => x.Key == claim.Key, ct);
                if (current is null)
                    throw;
            }
        }
        var expired = current.Until <= clock.GetUtcNow();
        if ((!current.Completed || !expired) && current.Fingerprint != claim.Fingerprint)
            return ClaimStatus.Conflict;
        if (!expired)
            return current.Completed ? ClaimStatus.Completed : ClaimStatus.Processing;
        if (!current.Completed && !allowTakeover)
            return ClaimStatus.Uncertain;

        var changed = await records.Where(x => x.Key == claim.Key && x.Owner == current.Owner &&
                x.Completed == current.Completed && x.Until == current.Until)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Owner, claim.Owner)
                .SetProperty(x => x.Fingerprint, claim.Fingerprint)
                .SetProperty(x => x.Until, claim.Until)
                .SetProperty(x => x.Completed, false), ct);
        return changed == 1 ? ClaimStatus.Acquired : ClaimStatus.Processing;
    }

    /// <summary>从独立会话读取指定键的持久化状态，供提交回执丢失时核实。</summary>
    /// <param name="key">已按操作范围区分的幂等键。</param>
    /// <param name="ct">查询取消信号。</param>
    /// <returns>可核对的最新记录，不存在时为空。</returns>
    public async Task<ExecutionRecord?> InspectAsync(string key, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EfSession>().Context.Set<ExecutionRecord>()
            .AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
    }

    /// <summary>在业务事务内按执行者条件标记完成，所有权丢失时阻止提交。</summary>
    /// <param name="claim">本次申请成功的原始记录。</param>
    /// <param name="until">成功回执的保留截止时刻。</param>
    /// <param name="ct">当前写入的取消信号。</param>
    /// <returns>完成标记写入任务，缺少事务或失去所有权时抛出异常。</returns>
    public async Task CompleteAsync(ExecutionRecord claim, DateTimeOffset until, CancellationToken ct)
    {
        var db = session.Context;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("完成幂等标记必须加入当前业务事务。");
        var count = await Owned(db, claim).ExecuteUpdateAsync(set => set.SetProperty(x => x.Completed, true)
            .SetProperty(x => x.Until, until), ct);
        if (count != 1)
        {
            var lost = new IdempotencyException(ClaimStatus.LostOwnership);
            manager.Current?.MarkRollbackOnly(lost);
            throw lost;
        }
    }

    /// <summary>确认回滚后在独立作用域移除自己仍持有的占位，不删除已完成或已接管的记录。</summary>
    /// <param name="claim">待释放的原始执行者记录。</param>
    /// <param name="ct">清理操作的取消信号。</param>
    /// <returns>条件删除任务，数据库失败交给调用方按结果未知处理。</returns>
    public async Task ReleaseAsync(ExecutionRecord claim, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        await Owned(db, claim).ExecuteDeleteAsync(ct);
    }

    /// <summary>在核实业务事实后尝试处置过期占位，观测快照已过时时不修改新记录。</summary>
    /// <param name="observed">此前读取的处理状态。</param>
    /// <param name="outcome">已经独立核实的执行结果。</param>
    /// <param name="retention">已完成回执的正保留时长。</param>
    /// <param name="ct">核实写入的取消信号。</param>
    /// <returns>成功处置一条记录时返回真，参数无效时抛出异常。</returns>
    public async Task<bool> ResolveAsync(ExecutionRecord observed, VerifiedOutcome outcome, TimeSpan retention, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (observed.Completed || observed.Until > now) return false;
        if (!Enum.IsDefined(outcome) || retention <= TimeSpan.Zero)
            throw new ArgumentException("必须明确核实结果并指定正值保留期。");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EfSession>().Context;
        var snapshot = Owned(db, observed).Where(x => x.Until == observed.Until && x.Fingerprint == observed.Fingerprint);
        if (outcome == VerifiedOutcome.NoEffect)
            return await snapshot.ExecuteDeleteAsync(ct) == 1;
        var until = now + retention;
        return await snapshot.ExecuteUpdateAsync(set => set.SetProperty(x => x.Completed, true)
            .SetProperty(x => x.Until, until), ct) == 1;
    }

    /// <summary>限制写入目标为同键、同执行者且仍在处理的记录。</summary>
    /// <param name="db">本次条件写入使用的上下文。</param>
    /// <param name="claim">提供键和执行者的原记录。</param>
    /// <returns>可继续组合条件的查询。</returns>
    private static IQueryable<ExecutionRecord> Owned(DbContext db, ExecutionRecord claim) =>
        db.Set<ExecutionRecord>().Where(x => x.Key == claim.Key && x.Owner == claim.Owner && !x.Completed);
}

/// <summary>在指定业务上下文中显式启用数据库幂等记录和事务支持。</summary>
public static class DatabaseIdempotencyExtensions
{
    // 仅对使用这份标准 UTC 映射的模型启用原生写入，自定义转换器仍交由 EF 处理。
    internal static readonly ValueConverter<DateTimeOffset, DateTime> UtcConverter = new(
        instant => instant.UtcDateTime,
        stored => new DateTimeOffset(DateTime.SpecifyKind(stored, DateTimeKind.Utc)));

    /// <summary>为标准幂等表启用 PostgreSQL 冲突忽略插入。首次插入不经过保存拦截器，依赖该拦截器的宿主应保留默认路径。</summary>
    /// <param name="builder">当前宿主的注册入口，设置对该宿主的数据库幂等存储生效。</param>
    /// <returns>原构建器。其他数据库继续使用默认实现。</returns>
    public static INexDddBuilder UsePostgreSqlClaimInsert(this INexDddBuilder builder)
    {
        builder.Services.TryAddSingleton<PostgreSqlClaimInsert>();
        return builder;
    }

    /// <summary>注册同事务完成的数据库幂等提供程序，要求宿主同时提供工作单元。</summary>
    /// <param name="builder">当前宿主的注册入口。</param>
    /// <param name="name">可选的存储名称，默认使用未命名存储。</param>
    /// <returns>可继续注册命令策略的构建器。</returns>
    public static INexDddBuilder AddDatabaseIdempotency(this INexDddBuilder builder, string? name = null)
    {
        builder.Services.TryAddScoped<IDatabaseIdempotencyCleanup, DatabaseIdempotencyCleanup>();
        return builder.AddIdempotency().RequireProvider<IUnitOfWorkManager>()
            .AddProvider<IIdempotencyStore, DatabaseIdempotency>(name);
    }

    /// <summary>在业务模型中配置占位表的唯一键、过期索引和 UTC 时间精度。</summary>
    /// <param name="model">当前写上下文的模型构建器。</param>
    /// <returns>可继续配置业务映射的构建器。</returns>
    public static ModelBuilder ConfigureDatabaseIdempotency(this ModelBuilder model)
    {
        var entity = model.Entity<ExecutionRecord>();
        entity.ToTable("NexExecutions");
        entity.HasKey(x => x.Key);
        entity.Property(x => x.Key).HasMaxLength(64);
        entity.Property(x => x.Owner).HasMaxLength(32);
        entity.Property(x => x.Fingerprint).HasMaxLength(128);
        entity.Property(x => x.Until).HasConversion(UtcConverter).HasPrecision(6);
        entity.HasIndex(x => x.Until);
        return model;
    }
}
