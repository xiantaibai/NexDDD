using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NexDDD.Idempotency;

namespace NexDDD.Provider.EntityFrameworkCore;

/// <summary>在显式选择优化的 PostgreSQL 宿主中，以主键约束仲裁幂等首次占位。</summary>
internal sealed class PostgreSqlClaimInsert
{
    /// <summary>仅对标准模型执行一次参数化插入，保留已有记录，其他映射继续使用原始 EF 路径。</summary>
    /// <param name="db">为本次占位独立创建的上下文，未参加业务事务。</param>
    /// <param name="claim">包含执行者、指纹和失效时刻的占位记录。</param>
    /// <param name="ct">数据库执行和等待冲突判定期间的取消信号。</param>
    /// <returns>插入一行才表示取得所有权，已有记录或模型不适用时返回假，数据库异常直接传播。</returns>
    internal async Task<bool> TryInsertAsync(DbContext db, ExecutionRecord claim, CancellationToken ct)
    {
        if (db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return false;
        var entity = db.Model.FindEntityType(typeof(ExecutionRecord));
        if (entity is null || entity.GetTableName() != "NexExecutions" || entity.GetSchema() != null ||
            entity.GetDeclaredQueryFilters().Any()) return false;
        var table = StoreObjectIdentifier.Table("NexExecutions");
        if (entity.GetProperties().Count() != 5 || entity.GetProperties().Any(p =>
                p.GetColumnName(table) != p.Name ||
                p.GetValueConverter() != (p.Name == nameof(ExecutionRecord.Until) ? DatabaseIdempotencyExtensions.UtcConverter : null)))
            return false;
        if (db is TenantDbContext tenant) tenant.CheckScope();

        // 状态由唯一键仲裁。已有键不能在此更新，须继续核对指纹、过期时间和原执行者。
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NexExecutions" ("Key", "Owner", "Fingerprint", "Until", "Completed")
            VALUES ({claim.Key}, {claim.Owner}, {claim.Fingerprint}, {claim.Until.UtcDateTime}, {claim.Completed})
            ON CONFLICT ("Key") DO NOTHING
            """, ct);
        return inserted == 1;
    }
}
