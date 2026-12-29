using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

/// <summary>为新建项目建立博客表和可选的幂等表，迁移历史由当前数据库单独管理。</summary>
[DbContext(typeof(BlogDb))]
[Migration("20261223000100_InitialBlog")]
public sealed class InitialSchema : Migration
{
    /// <summary>按目标驱动生成建表与索引操作，仅由显式迁移命令执行。</summary>
    /// <param name="migration">当前数据库对应的迁移操作集合。</param>
    protected override void Up(MigrationBuilder migration)
    {
        migration.CreateTable("Blogs", table => new
        {
            Id = table.Column<Guid>(nullable: false),
            Name = table.Column<string>(maxLength: 80, nullable: false),
            Code = table.Column<string>(maxLength: 30, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_Blogs", x => x.Id));
        migration.CreateIndex(BlogDb.CodeIndex, "Blogs", "Code", unique: true);
#if (idempotency)
        migration.CreateTable("NexExecutions", table => new
        {
            Key = table.Column<string>(maxLength: 64, nullable: false),
            Owner = table.Column<string>(maxLength: 32, nullable: false),
            Fingerprint = table.Column<string>(maxLength: 128, nullable: true),
            Until = table.Column<DateTime>(precision: 6, nullable: false),
            Completed = table.Column<bool>(nullable: false)
        }, constraints: table => table.PrimaryKey("PK_NexExecutions", x => x.Key));
        migration.CreateIndex("IX_NexExecutions_Until", "NexExecutions", "Until");
#endif
    }

    /// <summary>仅在明确回退首次迁移时移除本迁移建立的表，执行前须确认数据已备份。</summary>
    /// <param name="migration">用于登记逆向操作的迁移构建器。</param>
    protected override void Down(MigrationBuilder migration)
    {
#if (idempotency)
        migration.DropTable("NexExecutions");
#endif
        migration.DropTable("Blogs");
    }
}
