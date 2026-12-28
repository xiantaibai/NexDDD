# 从空目录接入水电表账户

准备 .NET 10.0.405、Bash、OpenSSL 和本机 Docker。只在空白隔离库执行。继续使用内存示例可按[最小模板](candidate.md)操作，以下 PostgreSQL 路径按需选用。

交接方按 [M7 记录](M7-results.json)校验原包 SHA-256，将 Core、EF Core 两包及下方微软 DI、Npgsql 和传递依赖放在独立只读目录，附带经核对的 SHA256SUMS。完整依赖版本见 M8-results.json 的 onboarding.libraries。接入方指定该目录的绝对路径 FEED，进入无仓库父目录的临时位置。无需 Trading、源码引用、公共包源或仓库构建文件。

```bash
set -eu
: "${FEED:?需要已核验的本地源}"
(cd "$FEED" && sha256sum -c SHA256SUMS)
cd "$(mktemp -d)"
export DOTNET_CLI_HOME="$PWD/home" NUGET_PACKAGES="$PWD/cache"
export ImportDirectoryBuildProps=false ImportDirectoryBuildTargets=false
dotnet new console -n WaterMeters --no-restore
cd WaterMeters
```

在当前目录逐个写入以下文件，覆盖生成的项目文件和 Program.cs。领域只使用 BCL 与 Core 的领域类型。应用自己定义归属、权限、金额精度、支付唯一键和回执。Access 中只有 AddNexDDD 开始的注册链负责启用框架能力。身份是合成数据，接入真实身份源时须在入口认证并校验租户成员关系。商户从已授权账户取得，不能信任回调传入的商户。租户内支付号唯一假设仅适用于此单渠道业务。

普通聚合用两个泛型仓储，无定制仓储。一份可见范围和一组条件用于分页、流式导出和 SQL 汇总。Page 两条 SQL，后续每个 Slice、导出和汇总各一条。批量操作不自动发布领域事件。此处验证顺序重复，遇并发冲突须核实后在新作用域处理，禁止盲重试。

### `WaterMeters.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NexDDD.Core" Version="[2.0.0-alpha.2]" />
    <PackageReference Include="NexDDD.Provider.EntityFrameworkCore" Version="[2.0.0-alpha.2]" />
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="[10.0.16]" />
    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="[10.0.4]" />
  </ItemGroup>
</Project>
```

### `Domain.cs`

```csharp
using NexDDD.Domain;

/// <summary>表户归属由租户及商户共同限定，仅允许分为最小单位的正向充值。</summary>
sealed class MeterAccount(long id, string merchant) : AggregateRoot(id), IHasTenant, IHasVersion
{
    public long? TenantId { get; private set; }
    public long Version { get; private set; }
    public string Merchant { get; private set; } = merchant;
    public decimal Balance { get; private set; } = 200;
    public void Credit(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount) throw new ArgumentOutOfRangeException(nameof(amount));
        Balance += amount;
    }
}

/// <summary>每个租户的支付号唯一，保留发生时的账户、商户和余额。</summary>
sealed class Posting(Guid id, long account, string merchant, string payment, DateTimeOffset at,
    decimal amount, decimal receipt) : AggregateRoot<Guid>(id), IHasTenant
{
    public long? TenantId { get; private set; }
    public long Account { get; private set; } = account;
    public string Merchant { get; private set; } = merchant;
    public string Payment { get; private set; } = payment;
    public DateTimeOffset At { get; private set; } = at;
    public decimal Amount { get; private set; } = amount;
    public decimal Receipt { get; private set; } = receipt;
}
```

### `Access.cs`

```csharp
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Provider.EntityFrameworkCore;
using Npgsql;

/// <summary>绑定租户上下文，保留商户写入条件并建立支付唯一约束。</summary>
sealed class MeterDb(DbContextOptions<MeterDb> options, ICurrentContext current) : TenantDbContext(options, current)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<MeterAccount>().Property(x => x.Merchant).IsConcurrencyToken();
        model.Entity<Posting>().Property(x => x.Merchant).IsConcurrencyToken();
        model.Entity<Posting>().HasIndex(x => new { x.TenantId, x.Payment }).IsUnique();
        model.ConfigureNexDDD(this);
    }
}

/// <summary>合成服务主体经入口认证后才能进入两个试点租户，受限主体只读商户 A。</summary>
sealed class Access(ICurrentContext current) : ITenantAccess, IDataRule<MeterAccount>, IDataRule<Posting>
{
    public bool CanEnter(Actor actor, TenantScope scope) => actor.Kind == ActorKind.Service &&
        actor.Id is "cashier" or "auditor" or "restricted" && scope.Id is 11 or 22;
    Expression<Func<MeterAccount, bool>> IDataRule<MeterAccount>.Read =>
        a => current.Actor.Id != "restricted" || a.Merchant == "A";
    Expression<Func<Posting, bool>> IDataRule<Posting>.Read =>
        p => current.Actor.Id != "restricted" || p.Merchant == "A";
    Expression<Func<MeterAccount, bool>> IDataRule<MeterAccount>.Write => a => current.Actor.Id == "cashier";
    Expression<Func<Posting, bool>> IDataRule<Posting>.Write => p => current.Actor.Id == "cashier";
}

/// <summary>只接受本机专用测试库。业务策略与通用仓储通过容器分别注册。</summary>
static class Startup
{
    public static ServiceProvider Build(List<string> sql)
    {
        if (Environment.GetEnvironmentVariable("NEXDDD_ENGINE") != "postgres")
            throw new InvalidOperationException("缺少本机隔离服务");
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("NEXDDD_TEST_PORT")!),
            Database = "nexddd_test", Username = "postgres",
            Password = Environment.GetEnvironmentVariable("NEXDDD_TEST_PASSWORD")
        };
        var services = new ServiceCollection();
        services.AddScoped<IDataRule<MeterAccount>, Access>();
        services.AddScoped<IDataRule<Posting>, Access>();
        services.AddScoped<Register>().AddScoped<Statement>();
        services.AddNexDDD().AddMultiTenancy<Access>((_, _) => connection.ConnectionString)
            .AddEntityFrameworkCore<MeterDb>(o => o.UseNpgsql(connection.ConnectionString)
                .LogTo(sql.Add, [RelationalEventId.CommandExecuted]));
        return services.BuildServiceProvider(true);
    }
}
```

### `Register.cs`

```csharp
using NexDDD.Context;
using NexDDD.Identity;
using NexDDD.Repositories;
using NexDDD.UnitOfWork;

/// <summary>在同一事务内登记余额与流水，重复调用返回原值，参数变化拒绝入账。</summary>
sealed class Register(IUnitOfWorkManager units, IRepository<MeterAccount, long> accounts,
    IRepository<Posting, Guid> postings, IIdGenerator<Guid> ids, ICurrentTenant current, ICurrentContext context)
{
    public async Task Open(long first, long second)
    {
        if (context.Actor.Id != "cashier") throw new UnauthorizedAccessException();
        await using var unit = await units.BeginAsync();
        await accounts.AddRangeAsync([new MeterAccount(first, "A"), new MeterAccount(second, "B")]);
        await unit.CompleteAsync();
    }

    public async Task<decimal> Pay(long id, string number, decimal amount, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(number);
        if (context.Actor.Id != "cashier") throw new UnauthorizedAccessException();
        await using var unit = await units.BeginAsync();
        var account = await accounts.GetAsync(id);
        if (account.TenantId != current.RequireId()) throw new UnauthorizedAccessException();
        var past = await postings.SingleOrDefaultAsync(x => x.Payment == number);
        if (past != null)
        {
            if (past.Account != id || past.Amount != amount) throw new ArgumentException("支付参数冲突");
            await unit.CompleteAsync();
            return past.Receipt;
        }
        account.Credit(amount);
        accounts.Update(account);
        await postings.AddAsync(new Posting(await ids.NextAsync(), id, account.Merchant, number,
            at.ToUniversalTime(), amount, account.Balance));
        await unit.CompleteAsync();
        return account.Balance;
    }
}
```

### `Statement.cs`

```csharp
using NexDDD.Repositories;

/// <summary>只导出授权范围内对账必需的三个字段。</summary>
sealed record Line(string Payment, long Account, decimal Amount);

/// <summary>在权限已生效的查询上复用时间和金额条件，支付号在当前租户内唯一。</summary>
sealed class Statement(ILinqQuery<Posting> entries)
{
    private static readonly Dictionary<string, Func<IQueryable<Posting>, IOrderedQueryable<Posting>>> Sort = new()
    {
        ["time"] = rows => rows.OrderBy(x => x.At),
        ["amount"] = rows => rows.OrderByDescending(x => x.Amount)
    };
    public IQueryable<Posting> Filter(DateTimeOffset from, DateTimeOffset until, decimal minimum) =>
        entries.Query().WhereInPeriod(x => x.At, from, until).Where(x => x.Amount >= minimum);
    public IQueryable<Line> Rows(IQueryable<Posting> rows, string field) =>
        rows.OrderByAllowed(field, Sort, x => x.Payment).Select(x => new Line(x.Payment, x.Account, x.Amount));
}
```

### `Program.cs`

```csharp
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Context;
using NexDDD.DependencyInjection;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;

var commands = new List<string>();
using var app = Startup.Build(commands);
app.ValidateNexDDD();
var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
foreach (long tenant in new[] { 11, 22 })
{
    var own = tenant == 11 ? 701L : 820L;
    var foreign = tenant == 11 ? 820L : 701L;
    await Scope(tenant, "cashier", async sp =>
    {
        if (tenant == 11) Require(await sp.GetRequiredService<MeterDb>().Database.EnsureCreatedAsync());
        await sp.GetRequiredService<Register>().Open(own, own + 1);
    });
    foreach (var id in Enumerable.Range(1, 6))
    {
        var number = $"P{id}";
        var account = id == 6 ? own + 1 : own;
        await Scope(tenant, "cashier", async sp =>
        {
            var amount = id == 5 ? 1m : 10m;
            var result = await sp.GetRequiredService<Register>().Pay(account, number, amount, time);
            Require(result == (id == 6 ? 210 : id == 5 ? 241 : 200 + 10 * id));
        });
    }
    await Scope(tenant, "cashier", async sp =>
    {
        var counter = sp.GetRequiredService<Register>();
        Require(await counter.Pay(own, "P1", 10, time) == 210);
        var repo = sp.GetRequiredService<IRepository<MeterAccount, long>>();
        Require((await repo.GetAsync(own)).Balance == 241 && (await repo.GetAsync(own + 1)).Balance == 210);
        Require(await repo.FindAsync(foreign) == null);
    });
    await Deny(tenant, "cashier", foreign, "cross");
    await Deny(tenant, "restricted", own + 1, "hidden");
    await Deny(tenant, "auditor", own, "write");
    await Deny(tenant, "restricted", own, "P1");
    foreach (var changed in new[] { (own, 11m), (own + 1, 10m) })
    {
        try
        {
            await Scope(tenant, "cashier", sp => sp.GetRequiredService<Register>().Pay(changed.Item1, "P1", changed.Item2, time));
            throw new Exception("换参重复入账");
        }
        catch (ArgumentException error) when (error.Message == "支付参数冲突") { }
    }
    foreach (var role in new[] { "auditor", "restricted" })
        await Scope(tenant, role, async sp =>
        {
            var account = sp.GetRequiredService<IRepository<MeterAccount, long>>();
            Require((await account.FindAsync(own + 1) == null) == (role == "restricted"));
            var report = sp.GetRequiredService<Statement>();
            var filtered = report.Filter(time, time.AddDays(1), 10);
            var sorted = report.Rows(filtered, "time");
            var expected = role == "restricted" ? 4 : 5;
            commands.Clear();
            var page = await sorted.ToPageAsync(1, 2);
            Require(page.Total == expected && commands.Count == 2);
            var rows = page.Items.ToList();
            for (int n = 2; rows.Count < expected; n++)
            {
                commands.Clear();
                var slice = await sorted.ToSliceAsync(n, 2);
                Require(commands.Count == 1 && slice.Items.Count > 0);
                rows.AddRange(slice.Items);
                Require(slice.HasMore == (rows.Count < expected));
            }
            commands.Clear();
            var export = new List<Line>();
            await foreach (var row in sorted.AsAsyncEnumerable()) export.Add(row);
            Require(commands.Count == 1 && rows.SequenceEqual(export));
            Require(rows.Select(x => x.Payment).SequenceEqual(expected == 4
                ? new[] { "P1","P2","P3","P4" } : new[] { "P1","P2","P3","P4","P6" }));
            Require(rows.All(x => x.Account == (x.Payment == "P6" ? own + 1 : own)));
            commands.Clear();
            Require(await filtered.SumAsync(x => x.Amount) == 10 * expected);
            Require(commands.Count == 1 && commands.Single().Contains("sum(", StringComparison.OrdinalIgnoreCase));
            Require((await report.Rows(filtered, "amount").ToListAsync()).SequenceEqual(rows));
            try { report.Rows(filtered, "secret"); throw new Exception("缺少排序字段检查"); }
            catch (ArgumentException) { }
            Console.WriteLine(JsonSerializer.Serialize(new { tenant, role, rows = rows.Count, sum = rows.Sum(x => x.Amount) }));
        });
}

async Task Scope(long tenant, string role, Func<IServiceProvider, Task> run)
{
    await using var scope = app.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, role));
    using var target = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(tenant));
    await run(sp);
}

async Task Deny(long tenant, string role, long account, string number)
{
    try
    {
        await Scope(tenant, role, sp => sp.GetRequiredService<Register>().Pay(account, number, 10, time));
        throw new Exception("越权写入被接受");
    }
    catch (Exception error) when (error is EntityNotFoundException or UnauthorizedAccessException) { }
}

static void Require(bool condition)
{
    if (!condition) throw new InvalidOperationException("核对失败");
}
```

## 构建与运行

```bash
dotnet restore --source "$FEED" -m:1
dotnet build -c Release --no-restore -m:1
(
  set -eu
  export NEXDDD_ENGINE=postgres
  export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
  export NEXDDD_TEST_PASSWORD="$POSTGRES_PASSWORD"
  localdocker() { docker --host=unix:///var/run/docker.sock "$@"; }
  id=$(localdocker run --rm -d -p 127.0.0.1::5432 -e POSTGRES_PASSWORD -e POSTGRES_DB=nexddd_test postgres:17-alpine)
  trap 'localdocker stop -t 2 "$id" >/dev/null' EXIT
  port=$(localdocker port "$id" 5432/tcp)
  export NEXDDD_TEST_PORT=${port##*:}
  for n in {1..90}; do
    if localdocker exec "$id" pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1; then
      dotnet bin/Release/net10.0/WaterMeters.dll
      exit 0
    fi
    sleep 1
  done
  exit 1
)
```

应见 11、22 两租户各自 auditor 5 行 50 元、restricted 4 行 40 元。P5 低于阈值，P6 属于商户 B。原回执 210，最终 A 余额 241。跨租户写、受限写、换参重复、未知排序、漏行和额外查询都会中断验收。仅用于临时库，现有库须走受审迁移。

维护者在仓库根目录执行 `bash v2/eng/verify.sh` 后用 `python3 v2/eng/verify_onboarding.py` 回放上述文档片段。首次接入从空目录手写完成，自动回放不引用或改写仓库样例。
