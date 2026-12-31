using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NexDDD.Authorization;
using NexDDD.Context;
using NexDDD.Dispatching;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Samples.Trading.Infrastructure;
using NexDDD.Web;
using Npgsql;

if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
    throw new InvalidOperationException("请用隔离数据库脚本启动交易 API。");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Username = "postgres", Database = "nexddd_test",
    Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
    Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
};
await using var app = TradingApi.Create(args, options => options.UseNpgsql(connection.ConnectionString));
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<TradingContext>();
    if (await db.Database.EnsureCreatedAsync())
    {
        db.Add(new Account(1, 200));
        await db.SaveChangesAsync();
    }
}
await app.RunAsync();

/// <summary>通过官方受保护票据辨认调用主体，交易另行验证账户权限，不提供公开的身份签发接口。</summary>
public static class TradingApi
{
    /// <summary>组装调用者认证、账户授权和按账户排队的入账端点。</summary>
    /// <param name="args">传给宿主的启动参数。</param>
    /// <param name="configure">配置交易库，使用非 PostgreSQL 提供程序时保留标准幂等路径。</param>
    /// <returns>由调用者负责运行和释放的应用，配置校验失败时抛出异常。</returns>
    public static WebApplication Create(string[] args, Action<DbContextOptionsBuilder> configure)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication(BearerTokenDefaults.AuthenticationScheme).AddBearerToken();
        builder.Services.AddHttpContextAccessor();
        var concurrent = builder.Configuration.GetValue("Trading:ConcurrentPayments", 12);
        var waitMs = builder.Configuration.GetValue("Trading:AdmissionWaitMs", 2000);
        if (concurrent <= 0 || concurrent > int.MaxValue - 64)
            throw new InvalidOperationException("Trading:ConcurrentPayments 必须为正数，并为 64 个等待名额预留容量。");
        if (waitMs <= 0)
            throw new InvalidOperationException("Trading:AdmissionWaitMs 必须为正整数毫秒数。");
        builder.Services.AddSingleton(_ => new PaymentAdmission(concurrent));
        builder.Services.AddScoped<IActorMapper, TradingActors>();
        builder.Services.AddScoped<IPermissionPolicy<PostPayment>, PostingAccess>();
        builder.Services.AddTrading(configure).UsePostgreSqlClaimInsert()
            .AddCommandQueue<PostPayment>(static command => command.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                maxWaiting: 64, maxWait: TimeSpan.FromSeconds(2))
            .AddWeb();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseNexDDD();
        app.MapGet("/actor", (ICurrentContext current) => current.Actor.Kind.ToString());
        app.MapPost("/payments", async (PostPayment payment, ICommandDispatcher commands, PaymentAdmission admission,
            HttpContext http, CancellationToken ct) =>
        {
            // 入口拒绝发生在创建业务事务和登记幂等键之前，不把已有交易的结果未知误报为过载。
            using var slot = await admission.EnterAsync(waitMs, ct);
            if (slot == null)
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "入账繁忙，请稍后重试。",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "Trading.Busy", ["traceId"] = http.TraceIdentifier
                    });
            return Results.Ok(await commands.SendAsync(payment, ct));
        });
        return app;
    }

    /// <summary>只接收认证后的主体类型和唯一标识，不接受外部输入直接指定系统身份。</summary>
    private sealed class TradingActors : IActorMapper
    {
        public Actor Map(ClaimsPrincipal principal)
        {
            if (principal.Identity?.IsAuthenticated != true) return Actor.Anonymous;
            var kind = principal.FindFirstValue("actor_kind") switch
            {
                "User" => ActorKind.User,
                "Service" => ActorKind.Service,
                "System" => ActorKind.System,
                _ => throw new UnauthorizedAccessException()
            };
            var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            return string.IsNullOrWhiteSpace(id) ? throw new UnauthorizedAccessException() : new Actor(kind, id);
        }
    }

    /// <summary>对系统、服务和用户执行相同的账户及借贷方向授权。</summary>
    private sealed class PostingAccess(IHttpContextAccessor http) : IPermissionPolicy<PostPayment>
    {
        public ValueTask<bool> AllowsAsync(PostPayment request, CancellationToken ct)
        {
            var principal = http.HttpContext?.User;
            var account = request.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return ValueTask.FromResult(principal?.Identity?.IsAuthenticated == true &&
                principal.HasClaim(request.Debit ? "debit" : "credit", account));
        }
    }
}
