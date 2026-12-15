using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NexDDD.Context;
using NexDDD.Dispatching;
using NexDDD.Domain;
using NexDDD.Idempotency;
using NexDDD.Integration;
using NexDDD.Locking;
using NexDDD.Provider.EntityFrameworkCore;
using NexDDD.Repositories;

namespace NexDDD.Samples.Trading.Messaging;

/// <summary>对设备待执行指令和报表事实分别建立租户范围内的业务唯一约束。</summary>
public sealed class ConsumerDb(DbContextOptions<ConsumerDb> options, ICurrentContext current) : TenantDbContext(options, current)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Instruction>().HasIndex(x => new { x.TenantId, x.BusinessKey }).IsUnique();
        model.Entity<Report>().HasIndex(x => new { x.TenantId, x.BusinessKey }).IsUnique();
        model.ConfigureNexDDD(this).ConfigureDatabaseIdempotency();
    }
}

/// <summary>设备服务只登记待执行指令，不向真实设备发送操作。</summary>
public sealed class Instruction(Guid id, string businessKey, string fingerprint) : AggregateRoot<Guid>(id), IHasTenant
{
    public long? TenantId { get; private set; }
    public string BusinessKey { get; private set; } = businessKey;
    public string Fingerprint { get; private set; } = fingerprint;
}

/// <summary>独立报表组的金额事实，与设备指令分开持久化。</summary>
public sealed class Report(Guid id, string businessKey, decimal amount, string fingerprint) : AggregateRoot<Guid>(id), IHasTenant
{
    public long? TenantId { get; private set; }
    public string BusinessKey { get; private set; } = businessKey;
    public decimal Amount { get; private set; } = amount;
    public string Fingerprint { get; private set; } = fingerprint;
}

/// <summary>将业务指令和消息投递号分离，同一笔付款重发仍使用原业务键。</summary>
public sealed record CreateInstruction(PaymentNotice Payment) : ICommand<Guid>
{
    public string BusinessKey => IdempotencyRule.Digest(Payment.Channel, Payment.Merchant, Payment.PaymentNo);
    public string Fingerprint => IdempotencyRule.Digest(Payment.AccountId.ToString(CultureInfo.InvariantCulture),
        Payment.Amount.ToString("G29", CultureInfo.InvariantCulture), Payment.Debit.ToString());
}

/// <summary>按付款流水识别指令，按目标账户串行化，锁覆盖消费事务。</summary>
public sealed class InstructionPolicy : IIdempotencyPolicy<CreateInstruction>, ICommandLockPolicy<CreateInstruction>
{
    public IdempotencyRule Describe(CreateInstruction command) =>
        new("device.issue", command.BusinessKey, command.Fingerprint) { CompletedRetention = TimeSpan.FromDays(30) };
    LockRule ICommandLockPolicy<CreateInstruction>.Describe(CreateInstruction command) =>
        new("device.account", command.Payment.AccountId.ToString(CultureInfo.InvariantCulture), TimeSpan.FromSeconds(10));
}

/// <summary>从有效租户的数据范围重建已登记指令的标识。</summary>
public sealed class ExistingInstruction(IReadRepository<Instruction, Guid> rows) : ICompletedResult<CreateInstruction, Guid>
{
    public async Task<Guid> ReadAsync(CreateInstruction command, CancellationToken ct) =>
        (await rows.ListAsync(x => x.BusinessKey == command.BusinessKey && x.Fingerprint == command.Fingerprint, x => x.Id, ct)).Single();
}

/// <summary>先核实持久事实，防止超过幂等保留期的重复交易创建新指令。</summary>
public sealed class CreateHandler(IRepository<Instruction, Guid> rows) : ICommandHandler<CreateInstruction, Guid>
{
    public async Task<Guid> HandleAsync(CreateInstruction request, CancellationToken ct)
    {
        var existing = (await rows.ListAsync(x => x.BusinessKey == request.BusinessKey,
            x => new { x.Id, x.Fingerprint }, ct)).SingleOrDefault();
        if (existing != null)
            return existing.Fingerprint == request.Fingerprint ? existing.Id : throw new IdempotencyException(ClaimStatus.Conflict);
        var id = Guid.CreateVersion7();
        await rows.AddAsync(new Instruction(id, request.BusinessKey, request.Fingerprint), ct);
        return id;
    }
}

/// <summary>仅为入账通知创建待执行指令，构造时必须已进入授权租户。</summary>
public sealed class DeviceHandler(ICommandDispatcher commands, ICurrentTenant current) : IIntegrationHandler<PaymentNotice>
{
    private readonly long _tenant = current.RequireId();
    public async Task HandleAsync(PaymentNotice item, IntegrationEnvelope message, CancellationToken ct)
    {
        if (_tenant != message.TenantId) throw new UnauthorizedAccessException();
        if (!item.Debit) await commands.SendAsync(new CreateInstruction(item), ct);
    }
}

/// <summary>报表组独立消费并核对同一业务键的账户、方向及金额。</summary>
public sealed class ReportHandler(IRepository<Report, Guid> reports) : IIntegrationHandler<PaymentNotice>
{
    public async Task HandleAsync(PaymentNotice item, IntegrationEnvelope message, CancellationToken ct)
    {
        var command = new CreateInstruction(item);
        var previous = (await reports.ListAsync(x => x.BusinessKey == command.BusinessKey, x => x.Fingerprint, ct)).SingleOrDefault();
        if (previous != null && previous != command.Fingerprint) throw new IdempotencyException(ClaimStatus.Conflict);
        if (previous == null)
            await reports.AddAsync(new Report(Guid.CreateVersion7(), command.BusinessKey,
                item.Debit ? -item.Amount : item.Amount, command.Fingerprint), ct);
    }
}
