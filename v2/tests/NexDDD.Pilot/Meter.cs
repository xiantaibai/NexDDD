/// <summary>隔离模拟设备端点。先核对设备服务的持久指令，再按指令号独立登记设备回执。</summary>
internal static class Meter
{
    internal static async Task<long> Execute(string sql, params (string Name, object Value)[] parameters)
    {
        await using var db = new NpgsqlConnection(ConsumerHost.Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand(sql, db);
        foreach (var parameter in parameters) query.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return (long?)await query.ExecuteScalarAsync() ?? 0L;
    }

    internal static Task Initialize() => Execute("""
        CREATE TABLE meter_receipt (instruction uuid PRIMARY KEY, tenant bigint NOT NULL, business text NOT NULL,
            fingerprint text NOT NULL, amount numeric NOT NULL, received timestamptz DEFAULT now(), UNIQUE(tenant,business));
        CREATE TABLE recovery_audit (evidence jsonb NOT NULL, step text NOT NULL, at_time timestamptz DEFAULT now());
        """);

    internal static Task Record(string evidence, string step) =>
        Execute("INSERT INTO recovery_audit(evidence, step) VALUES (CAST(@e AS jsonb), @s)", ("e", evidence), ("s", step));

    internal static async Task<(long, long)> Facts(IntegrationEnvelope message)
    {
        var command = new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!);
        (string, object)[] keys = [("tenant", message.TenantId!.Value), ("key", command.BusinessKey), ("fp", command.Fingerprint)];
        var instructions = await Execute("""
            SELECT COALESCE(sum(CASE WHEN "Fingerprint"=@fp THEN 1 ELSE -1 END),0)
            FROM "Instruction" WHERE "TenantId"=@tenant AND "BusinessKey"=@key
            """, keys);
        var receipts = await Execute("""
            SELECT COALESCE(sum(CASE WHEN fingerprint=@fp AND amount=@amount AND EXISTS (
                SELECT 1 FROM "Instruction" WHERE "Id"=instruction AND "TenantId"=@tenant AND "BusinessKey"=@key
            ) THEN 1 ELSE -1 END),0)
            FROM meter_receipt WHERE tenant=@tenant AND business=@key
            """, [.. keys, ("amount", command.Payment.Amount)]);
        Check(instructions >= 0 && receipts >= 0, "回执或指令不一致，禁止判定为无效果");
        return (instructions, receipts);
    }

    internal static async Task Receive(IntegrationEnvelope message)
    {
        await Register(message);
        Check(await Facts(message) == (1L, 1L), "设备指令和回执");
    }

    internal static async Task Register(IntegrationEnvelope message)
    {
        var command = new CreateInstruction(message.Data.Deserialize<PaymentNotice>()!);
        Check(!command.Payment.Debit, "扣费不得生成充值回执");
        await Execute("""
            INSERT INTO meter_receipt (instruction,tenant,business,fingerprint,amount)
            SELECT "Id","TenantId","BusinessKey","Fingerprint",@amount FROM "Instruction"
            WHERE "TenantId"=@tenant AND "BusinessKey"=@key AND "Fingerprint"=@fp
            ON CONFLICT (instruction) DO NOTHING
            """, ("tenant", message.TenantId!.Value), ("key", command.BusinessKey),
            ("fp", command.Fingerprint), ("amount", command.Payment.Amount));
    }

    internal static async Task<object> Verify()
    {
        var instructions = await Execute("""SELECT count(*) FROM "Instruction" """);
        var receipts = await Execute("SELECT count(*) FROM meter_receipt WHERE amount=100");
        var reports = await Execute("""SELECT count(*) FROM "Report" """);
        Check((instructions, receipts, reports) == (2L, 2L, 3L), "跨租户设备指令、模拟回执和独立报表");
        Check(await Execute("""SELECT sum("Amount")::bigint FROM "Report" WHERE "TenantId"=1""") == 40, "租户一报表");
        Check(await Execute("""SELECT sum("Amount")::bigint FROM "Report" WHERE "TenantId"=2""") == 100, "租户二报表");
        Check(await Execute("SELECT count(*) FROM recovery_audit") == 4, "核实前后审计");
        return new { instructions, receipts, reports };
    }
}
