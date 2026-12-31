using System.Linq.Expressions;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Locking;
using Microsoft.Extensions.Logging;

/// <summary>按已授权的租户和商户数据范围使用交易命令、持久回执、CAP 登记和对账投影。</summary>
internal sealed class Payments(IHost host)
{
    internal static IHost Create() => MessagingHost.Create(nex =>
    {
        nex.AddMultiTenancy<Access>((_, _) => MessagingHost.Connection);
        nex.Services.AddScoped<IDataRule<Account>, Accounts>();
        nex.Services.AddScoped<IDataRule<Ledger>, Entries>();
    }, exchange: "nexddd.consumers");

    /// <summary>只登记交易写入管线，不启动发件箱，供对照计算数据库事务阶段的成本。</summary>
    /// <returns>与消息宿主使用相同授权、队列与数据库的隔离写入宿主，由调用者释放。</returns>
    internal static IHost DatabaseOnly()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        var nex = builder.Services.AddTrading(o => o.UseNpgsql(MessagingHost.Connection))
            .UsePostgreSqlClaimInsert()
            .AddCommandQueue<PostPayment>(static x => x.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ConfigureBatch(nex);
        var host = builder.Build();
        host.Services.ValidateNexDDD();
        return host;
    }

    /// <summary>为所有批量场景复用相同的授权租户和数据访问规则。</summary>
    /// <param name="nex">当前写入宿主的构建器。</param>
    private static void ConfigureBatch(INexDddBuilder nex)
    {
        nex.AddMultiTenancy<Access>((_, _) => MessagingHost.Connection);
        nex.Services.AddScoped<IDataRule<Account>, BatchAccounts>();
        nex.Services.AddScoped<IDataRule<Ledger>, Entries>();
    }

    /// <summary>启动前组装可分配批量账户的交易消息写入端。</summary>
    /// <param name="timing">可选的数据库计量拦截器。</param>
    /// <param name="serialPublish">仅在对照组关闭 CAP 并行发送，保留相同的业务处理和消息确认方式。</param>
    /// <returns>由调用方启动和销毁的交易宿主。</returns>
    internal static IHost CreateBatch(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? timing = null,
        bool serialPublish = false) => MessagingHost.Create(nex =>
    {
        ConfigureBatch(nex);
        if (serialPublish)
            nex.Services.PostConfigure<DotNetCore.CAP.CapOptions>(options => options.EnablePublishParallelSend = false);
    }, timing, exchange: "nexddd.consumers");

    /// <summary>试点预置账户清单。租户号与账户主键相互独立。</summary>
    private sealed class BatchAccounts(ICurrentContext current) : IDataRule<Account>
    {
        internal static long[] Owned(long tenant) => tenant switch
        {
            1 => Enumerable.Range(101, 40).Select(i => (long)i).ToArray(),
            2 => [201, 202],
            _ => []
        };
        private readonly long[] _accounts = Owned(current.RequireId());
        public Expression<Func<Account, bool>> Read => row => _accounts.Contains(row.Id);
        public Expression<Func<Account, bool>> Write => row => _accounts.Contains(row.Id) && current.Actor.Id == "cashier";
    }

    internal static async Task Initialize(IHost writer, bool batch = false)
    {
        await using var scope = writer.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, "cashier"));
        var db = sp.GetRequiredService<TradingContext>();
        Check(await db.Database.EnsureCreatedAsync(), "须为新建隔离数据库");
        await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION pg_stat_statements");
        foreach (var tenant in new long[] { 1, 2 })
        {
            using var target = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(tenant));
            await using var entry = writer.Services.CreateAsyncScope();
            var seed = entry.ServiceProvider.GetRequiredService<TradingContext>();
            foreach (var id in batch ? BatchAccounts.Owned(tenant) : new[] { tenant })
                seed.Add(new Account(id, 200));
            await seed.SaveChangesAsync();
        }
    }

    internal async Task<T> InScope<T>(long tenant, string role, Func<IServiceProvider, Task<T>> run)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        using var actor = sp.GetRequiredService<IActorScope>().Enter(new Actor(ActorKind.Service, role));
        using var target = sp.GetRequiredService<ITenantScope>().Change(TenantScope.For(tenant));
        return await run(sp);
    }

    internal Task<Receipt> Send(long tenant, PostPayment request) => InScope(tenant, "cashier",
        sp => sp.GetRequiredService<ICommandDispatcher>().SendAsync(request));

    internal Task<Receipt> Post(long tenant, PostPayment request, CancellationToken ct) =>
        InScope(tenant, "cashier", sp => sp.GetRequiredService<IConcurrencyRetry>().SendAsync(request, 64, ct));

    internal async Task Publish(IntegrationEnvelope message)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetProvider<IIntegrationTransport>().PublishAsync(message, default);
    }

    internal async Task<IntegrationEnvelope> Notice(string number, long tenant)
    {
        await using var db = new NpgsqlConnection(MessagingHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("""SELECT "Content" FROM cap.published WHERE "Content" LIKE @filter""", db);
        query.Parameters.AddWithValue("filter", "%" + number + "%");
        await using var reader = await query.ExecuteReaderAsync();
        var found = new List<IntegrationEnvelope>();
        while (await reader.ReadAsync())
        {
            using var json = JsonDocument.Parse(reader.GetString(0));
            var value = json.RootElement.EnumerateObject().Single(p => p.Name.Equals("value", StringComparison.OrdinalIgnoreCase)).Value;
            var envelope = value.Deserialize<IntegrationEnvelope>(JsonSerializerOptions.Web)!;
            if (envelope.TenantId == tenant && envelope.CorrelationId == number) found.Add(envelope);
        }
        return found.Single();
    }

    internal async Task<List<object>> VerifyReplay(PostPayment first)
    {
        var debit = first with { PaymentNo = "debit", Debit = true, Amount = 60, Merchant = "restricted" };
        Check((await Send(1, debit)).Balance == 240, "扣费");
        await InScope(1, "cashier", async sp =>
        {
            var key = new PaymentPolicy().Describe(first).Key(sp.GetRequiredService<IOperationScope>().Key);
            var db = sp.GetRequiredService<TradingContext>();
            var count = await db.Set<ExecutionRecord>().Where(x => x.Key == key && x.Completed)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Until, DateTimeOffset.UtcNow.AddDays(-1)));
            Check(count == 1 && await sp.GetRequiredService<IDatabaseIdempotencyCleanup>().DeleteExpiredAsync() == 1,
                "清理原充值技术回执");
            Check(!await db.Set<ExecutionRecord>().AnyAsync(x => x.Key == key), "过期回执仍存在");
            return true;
        });

        foreach (var changed in new[] { first with { AccountId = 2 }, first with { Amount = 101 } })
        {
            try { await Send(1, changed); throw new InvalidOperationException("接受了换参请求"); }
            catch (IdempotencyException error) when (error.Status == ClaimStatus.Conflict) { }
        }
        var original = await Send(1, first);
        Check(original.Balance == 300, "清理后历史回执");
        var results = new List<object>();
        foreach (var id in new long[] { 1, 2 })
            await InScope(id, "cashier", async sp =>
            {
                var db = sp.GetRequiredService<TradingContext>();
                var balance = (await db.Set<Account>().SingleAsync(a => a.Id == id)).Balance;
                var partition = sp.GetRequiredService<IOperationScope>().Key;
                var entries = db.Set<Ledger>().Where(x => x.Scope == partition);
                var ledger = await entries.CountAsync();
                var receipt = (await entries.SingleAsync(x => x.PaymentNo == first.PaymentNo)).Balance;
                Check(balance == (id == 1 ? 240 : 300) && ledger == (id == 1 ? 2 : 1) && receipt == 300,
                    "当前余额、唯一充值和历史回执");
                results.Add(new { tenant = id, balance, receipt, ledger });
                return true;
            });
        return results;
    }

    internal Task CheckScope(long tenant, string role, int count, decimal total) => InScope(tenant, role, async sp =>
    {
        var service = sp.GetRequiredService<PaymentReport>();
        var filter = new StatementFilter(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var list = await service.Rows(filter).ToListAsync();
        var export = new List<StatementRow>();
        await foreach (var item in service.Rows(filter).AsAsyncEnumerable()) export.Add(item);
        var sum = await service.Filter(filter).SumAsync(x => x.Debit ? -x.Amount : x.Amount);
        Check(list.Count == count && list.SequenceEqual(export) && sum == total && list.Sum(x => x.Net) == total &&
            list.Count(x => x.PaymentNo == "meter" && x.Net == 100) == 1, "列表、统计、导出、交易流水");
        return true;
    });

    /// <summary>仅允许试点内的收银和报表服务进入预置的两个合成租户。</summary>
    private sealed class Access : ITenantAccess
    {
        public bool CanEnter(Actor actor, TenantScope target) => actor.Kind == ActorKind.Service &&
            actor.Id is "cashier" or "limited" or "full" && target.Id is 1 or 2;
    }

    /// <summary>合成数据中每租户只有一个同号账户，按主键限定读写。</summary>
    private sealed class Accounts(ICurrentContext current) : IDataRule<Account>
    {
        public Expression<Func<Account, bool>> Read => row => row.Id == current.RequireId();
        public Expression<Func<Account, bool>> Write => row => row.Id == current.RequireId() && current.Actor.Id == "cashier";
    }

    /// <summary>仅收银服务通过交易处理器登记流水，受限报表不得查看其他商户。</summary>
    private sealed class Entries(ICurrentContext current, IOperationScope partition) : IDataRule<Ledger>
    {
        public Expression<Func<Ledger, bool>> Read => row => row.Scope == partition.Key &&
            (current.Actor.Id != "limited" || row.Merchant == "M");
        public Expression<Func<Ledger, bool>> Write => _ => current.Actor.Id == "cashier";
    }
}
