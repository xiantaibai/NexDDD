using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq.Expressions;
using NexDDD.Dispatching;
using NexDDD.DomainEvents;
using NexDDD.Idempotency;
using NexDDD.Identity;
using NexDDD.Repositories;
using NexDDD.Samples.Trading.Domain;

namespace NexDDD.Samples.Trading.Application;

/// <summary>接收支付方重试时保持稳定的业务编号，人民币以元为单位。</summary>
public sealed record PostPayment(long AccountId, [property: Required, MaxLength(32)] string Channel,
    [property: Required, MaxLength(32)] string Merchant, [property: Required, MaxLength(64)] string PaymentNo,
    decimal Amount, bool Debit = false) : ICommand<Receipt>;

/// <summary>返回该笔交易记录的余额，重复请求不会看到之后的交易变化。</summary>
public sealed record Receipt(string PaymentNo, decimal Balance);

/// <summary>从稳定的交易号和规范化的金额、账户、方向提取幂等依据。</summary>
public sealed class PaymentPolicy : IIdempotencyPolicy<PostPayment>
{
    public IdempotencyRule Describe(PostPayment command) => new("account.post.v1",
        IdempotencyRule.Digest(command.Channel, command.Merchant, command.PaymentNo),
        IdempotencyRule.Digest(command.AccountId.ToString(CultureInfo.InvariantCulture), "CNY",
            command.Amount.ToString("G29", CultureInfo.InvariantCulture), command.Debit ? "debit" : "credit"));
}

/// <summary>通过受限聚合仓储执行资金变更，避免持久层替代业务校验。</summary>
/// <param name="accounts">当前工作单元中可跟踪变更的账户仓储。</param>
/// <param name="clock">用于确定流水发生时刻的业务时钟。</param>
/// <param name="scope">当前操作分区，单租户宿主可省略。</param>
public sealed class PostingHandler(IRepository<Account, long> accounts, TimeProvider clock, IOperationScope? scope = null)
    : ICommandHandler<PostPayment, Receipt>
{
    private readonly IReadRepository<Ledger, Guid>? _ledger;
    private readonly ILinqQuery<Ledger>? _entries;

    /// <summary>交易宿主通过流水仓储核对永久回执。同一工作单元提供可组合查询时，将查重合并到账户加载。</summary>
    /// <param name="accounts">受数据权限约束的账户写仓储。</param>
    /// <param name="clock">当前业务时钟。</param>
    /// <param name="ledger">读取历史回执所需的流水仓储。</param>
    /// <param name="scope">与幂等键相同的业务范围。</param>
    /// <param name="entries">与账户仓储共用上下文的受限流水查询，省略时仍分两次读取。</param>
    public PostingHandler(IRepository<Account, long> accounts, TimeProvider clock,
        IReadRepository<Ledger, Guid> ledger, IOperationScope? scope = null, ILinqQuery<Ledger>? entries = null)
        : this(accounts, clock, scope) => (_ledger, _entries) = (ledger, entries);

    /// <summary>新付款通过账户聚合入账。遇到已生效的交易号，核对原始意图并返回当时的余额。</summary>
    /// <param name="command">包含业务唯一键、目标账户、金额和借贷方向的请求。</param>
    /// <param name="ct">向数据库读取传递的取消信号。</param>
    /// <returns>本笔交易的回执。参数冲突、账户不可见或领域拒绝时由外层工作单元回滚。</returns>
    public async Task<Receipt> HandleAsync(PostPayment command, CancellationToken ct)
    {
        Account account;
        if (_entries != null && _ledger != null)
        {
            // 查重只按流水唯一键匹配。把账户或金额加入条件会让更改参数的重放误入新交易分支。
            var existing = _entries.Query().Where(ReadReceipt.Matches(scope, command));
            var candidate = await accounts.SingleOrDefaultAsync(
                row => row.Id == command.AccountId && !existing.Any(), ct);
            if (candidate == null)
                return await ReadReceipt.FindAsync(_ledger, scope, command, ct) ?? throw new EntityNotFoundException();
            account = candidate;
        }
        else
        {
            if (_ledger != null && await ReadReceipt.FindAsync(_ledger, scope, command, ct) is { } original)
                return original;
            account = await accounts.GetAsync(command.AccountId, ct);
        }
        account.Post(scope?.Key ?? "single", command.Channel, command.Merchant, command.PaymentNo, command.Amount,
            command.Debit, clock.GetUtcNow());
        accounts.Update(account);
        return new Receipt(command.PaymentNo, account.Balance);
    }
}

/// <summary>将每次成功变更登记到同一事务的独立流水表。</summary>
public sealed class LedgerWriter(IRepository<Ledger, Guid> ledger, IIdGenerator<Guid> ids) : IDomainEventHandler<Posted>
{
    public async Task HandleAsync(Posted item, CancellationToken ct) =>
        await ledger.AddAsync(new Ledger(await ids.NextAsync(ct), item.Scope, item.Channel, item.Merchant,
            item.PaymentNo, item.AccountId, item.Amount, item.Debit, item.Balance, item.OccurredAt), ct);
}

/// <summary>限定同租户和相同交易参数，从唯一明细读取已完成的回执。</summary>
/// <param name="ledger">按数据权限过滤的流水读仓储。</param>
/// <param name="scope">当前操作分区，单租户宿主可省略。</param>
public sealed class ReadReceipt(IReadRepository<Ledger, Guid> ledger, IOperationScope? scope = null)
    : ICompletedResult<PostPayment, Receipt>
{
    /// <summary>已确认幂等完成时恢复原回执，若找不到对应流水则要求调用者核实。</summary>
    /// <param name="command">重放的原始付款意图。</param>
    /// <param name="ct">向流水读取传递的取消信号。</param>
    /// <returns>原付款的回执，参数不符或凭据缺失时抛出幂等异常。</returns>
    public async Task<Receipt> ReadAsync(PostPayment command, CancellationToken ct) =>
        await FindAsync(ledger, scope, command, ct) ?? throw new IdempotencyException(ClaimStatus.Uncertain);

    /// <summary>为存在性判断和回执投影生成同一个流水唯一键条件。</summary>
    /// <param name="scope">可信业务范围，未提供时使用单租户分区。</param>
    /// <param name="command">提供渠道、商户和付款号的入账命令。</param>
    /// <returns>可与仓储原有权限条件组合的查询表达式。</returns>
    internal static Expression<Func<Ledger, bool>> Matches(IOperationScope? scope, PostPayment command)
    {
        var key = scope?.Key ?? "single";
        return x => x.Scope == key && x.Channel == command.Channel &&
            x.Merchant == command.Merchant && x.PaymentNo == command.PaymentNo;
    }

    /// <summary>按唯一键读取回执并核对业务意图，重复请求不使用当前账户余额。</summary>
    /// <param name="rows">流水读仓储。</param>
    /// <param name="scope">可信操作分区。</param>
    /// <param name="command">待核对账户、金额和方向的命令。</param>
    /// <param name="ct">读取期间响应的取消信号。</param>
    /// <returns>不存在可见流水时返回空，已存在但意图不同则报告冲突。</returns>
    internal static async Task<Receipt?> FindAsync(IReadRepository<Ledger, Guid> rows, IOperationScope? scope,
        PostPayment command, CancellationToken ct)
    {
        var receipts = await rows.ListAsync(Matches(scope, command),
            x => new { x.AccountId, x.Amount, x.Debit, x.PaymentNo, x.Balance }, ct);
        if (receipts.Count == 0) return null;
        var row = receipts.Single();
        if (row.AccountId != command.AccountId || row.Debit != command.Debit || row.Amount != command.Amount)
            throw new IdempotencyException(ClaimStatus.Conflict);
        return new Receipt(row.PaymentNo, row.Balance);
    }
}
