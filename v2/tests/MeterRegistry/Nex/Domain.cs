using NexDDD.Domain;

/// <summary>水电表档案只允许修改在用表的名称，停用保留原表号。</summary>
sealed class Meter(Guid id, string number, string merchant, string name, DateTimeOffset installed)
    : AggregateRoot<Guid>(id), IHasTenant, IHasVersion
{
    public long? TenantId { get; private set; }
    public long Version { get; private set; }
    public string Number { get; private set; } = Required(number);
    public string Merchant { get; private set; } = Required(merchant);
    public string Name { get; private set; } = Required(name);
    public bool Active { get; private set; } = true;
    public DateTimeOffset Installed { get; private set; } = installed.ToUniversalTime();

    private static string Required(string value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("必填项不能为空") : value.Trim();

    public void Rename(string name)
    {
        if (!Active) throw new InvalidOperationException("档案已停用");
        Name = Required(name);
    }

    public void Disable() => Active = false;
}
