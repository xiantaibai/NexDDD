using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexDDD.DependencyInjection;
using NexDDD.Idempotency;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Samples.Trading.Application;
using NexDDD.Samples.Trading.Domain;
using NexDDD.Validation;

namespace NexDDD.Samples.Trading.Infrastructure;

/// <summary>把账户、交易唯一约束与幂等完成标记放在同一个数据库。</summary>
public sealed class TradingContext(DbContextOptions<TradingContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        ConfigureBusinessTables(model);
        model.ConfigureDatabaseIdempotency();
    }

    /// <summary>供同一交易示例在既有业务表上独立演练不同版本的占位映射。</summary>
    public static void ConfigureBusinessTables(ModelBuilder model)
    {
        model.Entity<Account>().Property(x => x.Balance).HasPrecision(18, 2);
        var ledger = model.Entity<Ledger>();
        ledger.Property(x => x.Amount).HasPrecision(18, 2);
        ledger.Property(x => x.Balance).HasPrecision(18, 2);
        ledger.Property(x => x.Scope).HasMaxLength(64);
        ledger.Property(x => x.Channel).HasMaxLength(32);
        ledger.Property(x => x.Merchant).HasMaxLength(32);
        ledger.Property(x => x.PaymentNo).HasMaxLength(64);
        ledger.HasIndex(x => new { x.Scope, x.Channel, x.Merchant, x.PaymentNo }).IsUnique();
        model.ConfigureNexDDD();
        model.AuditChanges<Ledger>(nameof(Ledger.Amount), nameof(Ledger.Debit), nameof(Ledger.Balance));
    }
}

/// <summary>固定示例中的验证、独立占位和事务顺序，由宿主选择数据库。</summary>
public static class TradingExtensions
{
    public static INexDddBuilder AddTrading(this IServiceCollection services, Action<DbContextOptionsBuilder> configure)
    {
        services.AddScoped<PaymentReport>();
        services.AddScoped<ICompletedResult<PostPayment, Receipt>, ReadReceipt>();
        return services.AddNexDDD().AddHandler<PostingHandler>().AddHandler<LedgerWriter>().AddValidation()
            .AddEntityFrameworkCore<TradingContext>(configure)
            .AddDatabaseIdempotency().AddIdempotencyPolicy<PostPayment, PaymentPolicy>();
    }
}
