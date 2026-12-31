using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.Dispatching;
using NexDDD.Idempotency;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Infrastructure;

namespace NexDDD.Database.Tests;

/// <summary>用真实驱动的连接池和提交连接区分未执行、已执行但未确认两种恢复路径。</summary>
public sealed partial class TradingTests
{
    /// <summary>独占单连接池并等待第二个请求超时，核对未入账，释放连接后同号重试只能产生一笔流水。</summary>
    /// <returns>对账使用不受限的另一个连接池，任何部分写入、无法恢复或重复入账均失败。</returns>
    [DatabaseFact]
    public async Task ExhaustedPoolTimesOutBeforePostingAndRecoversWithOriginalNumber()
    {
        var limits = TestDatabase.Engine switch
        {
            "postgres" => ";MaxPoolSize=1;Timeout=2",
            "mysql" => ";MaximumPoolSize=1;ConnectionTimeout=2",
            "sqlserver" => ";Max Pool Size=1;Connect Timeout=2",
            _ => throw new InvalidOperationException("未知数据库。")
        };
        var services = new ServiceCollection();
        services.AddTrading(o => TestDatabase.ConfigureConnection(o, TestDatabase.Connection() + limits));
        await using var host = services.BuildServiceProvider(true);
        await using var direct = Build();
        var order = new PostPayment(26, "P", "M", "exhausted", 100);
        await using (var blocker = host.CreateAsyncScope())
        {
            var db = blocker.ServiceProvider.GetRequiredService<TradingContext>();
            await db.Database.OpenConnectionAsync();
            var started = Stopwatch.GetTimestamp();
            var attempt = Send(host, order);
            var failure = await Record.ExceptionAsync(() => attempt.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.True(attempt.IsFaulted, "驱动必须自行报告连接池超时");
            Assert.True(failure is DbException or InvalidOperationException or TimeoutException, failure?.GetType().Name);
            Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 1, 15);
            await AssertState(direct, 26, 200, 0);
        }
        var receipt = await Send(host, order);
        Assert.Equal(300, receipt.Balance);
        Assert.Equal(receipt, await Send(direct, order));
        await AssertState(direct, 26, 300, 1);
    }

    /// <summary>丢弃真实业务提交响应且暂不可查回执，验证显式并发重试仍向调用方报告未决。</summary>
    /// <returns>独立连接查到原始付款后再并行提交同号请求，全部须返回同一回执且版本只增加一次。</returns>
    [DatabaseFact]
    public async Task DroppedCommitWithRetryBudgetNeedsVerificationBeforeParallelReplay()
    {
        await using var link = new CommitLink();
        var services = new ServiceCollection();
        services.AddTrading(options =>
        {
            TestDatabase.ConfigureConnection(options, TestDatabase.Connection(loopbackPort: link.Port) + ";Pooling=false");
            options.AddInterceptors(link);
        });
        services.AddScoped<ICompletedResult<PostPayment, Receipt>, UnavailableReceipt>();
        await using var host = services.BuildServiceProvider(true);
        await using var scope = host.CreateAsyncScope();
        var retry = scope.ServiceProvider.GetRequiredService<IConcurrencyRetry>();
        var order = new PostPayment(27, "P", "M", "lost-retry", 100);
        var failure = await Assert.ThrowsAsync<IdempotencyException>(() => retry.SendAsync(order, 4));
        Assert.True(link.Dropped);
        Assert.Equal(ClaimStatus.Uncertain, failure.Status);
        await using var direct = Build();
        await AssertState(direct, 27, 300, 1);
        var receipts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Send(direct, order)));
        Assert.Equal(300, Assert.Single(receipts.Distinct()).Balance);
        await AssertState(direct, 27, 300, 1);
    }
}
