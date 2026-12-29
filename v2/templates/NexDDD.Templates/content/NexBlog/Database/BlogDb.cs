using Microsoft.EntityFrameworkCore;
using NexDDD.Domain;
using NexDDD.Provider.EntityFrameworkCore;

/// <summary>配置博客模型和短码唯一性，只把明确命中业务索引的冲突转换成对外错误。</summary>
/// <param name="options">由宿主按所选数据库构造的配置。</param>
internal sealed class BlogDb(DbContextOptions<BlogDb> options) : DbContext(options)
{
    /// <summary>短码唯一索引的稳定名称，与迁移和异常匹配规则保持一致。</summary>
    internal const string CodeIndex = "UX_Blogs_Code";

    /// <summary>先配置业务字段和唯一索引，再应用框架聚合约定。</summary>
    /// <param name="model">当前数据库驱动的模型构建器。</param>
    protected override void OnModelCreating(ModelBuilder model)
    {
        var blog = model.Entity<Blog>();
        blog.ToTable("Blogs");
        blog.Property(x => x.Name).HasMaxLength(80);
        blog.Property(x => x.Code).HasMaxLength(30);
        blog.HasIndex(x => x.Code).IsUnique().HasDatabaseName(CodeIndex);
        model.ConfigureNexDDD();
#if (idempotency)
        model.ConfigureDatabaseIdempotency();
#endif
    }

    /// <summary>保留数据库的并发保护，其他约束、网络错误和取消继续交给工作单元处理。</summary>
    /// <param name="acceptAllChangesOnSuccess">沿用调用方的状态跟踪策略。</param>
    /// <param name="ct">当前命令的取消信号。</param>
    /// <returns>写入的条目数，短码冲突时抛出可公开的领域错误。</returns>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        try { return await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct); }
        catch (DbUpdateException error) when (error.Entries.Any(e => e.Entity is Blog) && IsDuplicateCode(error.InnerException))
        {
            throw new DomainException(new ErrorDefinition("Blog.CodeTaken", "该短码已被使用。"));
        }
    }

    /// <summary>同时核对驱动错误号和索引，防止把主键冲突或其他业务表的错误误报为短码重复。</summary>
    /// <param name="error">数据库驱动返回的底层异常。</param>
    /// <returns>仅短码索引唯一性冲突返回真。</returns>
    private static bool IsDuplicateCode(Exception? error) =>
#if (postgres)
        error is Npgsql.PostgresException { SqlState: "23505", ConstraintName: CodeIndex };
#endif
#if (sqlserver)
        error is Microsoft.Data.SqlClient.SqlException { Number: 2601 } sql &&
        sql.Message.Contains($"'{CodeIndex}'", StringComparison.Ordinal);
#endif
#if (mysql)
        error is MySql.Data.MySqlClient.MySqlException { Number: 1062 } sql &&
        (sql.Message.Contains($"'Blogs.{CodeIndex}'", StringComparison.OrdinalIgnoreCase) ||
         sql.Message.Contains($"'{CodeIndex}'", StringComparison.OrdinalIgnoreCase));
#endif
}
