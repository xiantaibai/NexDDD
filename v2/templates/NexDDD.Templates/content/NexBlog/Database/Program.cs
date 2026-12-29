using Microsoft.EntityFrameworkCore;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Web;
#if (idempotency)
using NexDDD.Idempotency;
#endif

var migrate = args is ["--migrate"];
var builder = WebApplication.CreateBuilder(migrate ? [] : args);
var connection = builder.Configuration.GetConnectionString("Blog");
if (string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException("请通过宿主机密配置提供 ConnectionStrings__Blog，不要把连接信息写入源码。");

var nex = builder.Services.AddNexDDDWeb<CreateBlogHandler>();
#if (postgres)
nex.AddEntityFrameworkCore<BlogDb>(options => options.UseNpgsql(connection));
#endif
#if (mysql)
nex.AddEntityFrameworkCore<BlogDb>(options => options.UseMySQL(connection));
#endif
#if (sqlserver)
nex.AddEntityFrameworkCore<BlogDb>(options => options.UseSqlServer(connection));
#endif
#if (idempotency)
nex.AddDatabaseIdempotency().AddIdempotencyPolicy<CreateBlogCommand, BlogPolicy>();
#endif

await using var app = builder.Build();
if (migrate)
{
    // 迁移作为显式部署步骤执行，正常监听请求时不用授予建表权限。
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<BlogDb>().Database.MigrateAsync();
    return;
}

app.UseNexDDD();
app.MapCommand<CreateBlogCommand, Guid>("/blogs");
app.MapQuery<GetBlogQuery, BlogDto>("/blogs/{id:guid}");
await app.RunAsync();
