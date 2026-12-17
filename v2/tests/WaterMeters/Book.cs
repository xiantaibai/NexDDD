/// <summary>独立核对使用的合成业务预期。余额取自调用方获得的原始回执。</summary>
sealed record Payment(long Tenant, Charge Request, decimal Receipt);

/// <summary>通过独立连接从流水、消息、双组投影和模拟设备凭证逐笔核实结果。</summary>
static class Book
{
    internal static async Task<object?> Sql(string sql, params object[] args)
    {
        await using var db = new NpgsqlConnection(Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand(sql, db);
        foreach (var item in args) query.Parameters.AddWithValue(item);
        return await query.ExecuteScalarAsync();
    }

    internal static async Task Init(Client client)
    {
        Check(await client.Scope(11, "cashier", sp => sp.GetRequiredService<MeterDb>().Database.EnsureCreatedAsync()),
            "需要新容器");
        await Sql("""
            CREATE EXTENSION pg_stat_statements;
            CREATE TABLE meter_ack(tenant bigint, payment text, instruction uuid UNIQUE NOT NULL, amount numeric NOT NULL,
                fingerprint text NOT NULL, PRIMARY KEY(tenant,payment));
            CREATE TABLE meter_review(id uuid PRIMARY KEY, tenant bigint NOT NULL, payment text NOT NULL,
                evidence text NOT NULL, reviewer text, verdict text, result text, UNIQUE(tenant,payment));
            """);
    }

    internal static async Task Seed(Client client, long tenant, params long[] ids)
    {
        await client.Scope(tenant, "cashier", async sp =>
        {
            var db = sp.GetRequiredService<MeterDb>();
            foreach (var id in ids) db.Add(new MeterAccount(id, id is 702 or 802 ? "B" : "A"));
            return await db.SaveChangesAsync();
        });
    }

    internal static async Task Ack(long tenant, Charge c)
    {
        await Sql("""
            INSERT INTO meter_ack(tenant,payment,instruction,amount,fingerprint)
            SELECT "TenantId","Payment","Id","Amount",$5 FROM "Projection"
            WHERE "Kind"='device' AND "TenantId"=$1 AND "Payment"=$2 AND "Account"=$3 AND "Amount"=$4
            ON CONFLICT (tenant,payment) DO NOTHING
            """, tenant, c.Payment, c.Account, c.Amount, c.Fingerprint);
    }

    internal static async Task<bool> Matches(Payment p)
    {
        var c = p.Request;
        return (long)(await Sql("""
            SELECT count(*) FROM "Posting" l
            JOIN "Projection" d ON d."TenantId"=l."TenantId" AND d."Payment"=l."Payment" AND d."Kind"='device'
            JOIN meter_ack a ON a.tenant=d."TenantId" AND a.payment=d."Payment" AND a.instruction=d."Id"
            WHERE l."TenantId"=$1 AND l."Payment"=$2 AND l."Account"=$3 AND d."Account"=$3 AND
                l."Amount"=$4 AND d."Amount"=$4 AND a.amount=$4 AND a.fingerprint=$5 AND l."Receipt"=$6 AND d."Balance"=$6
            """, p.Tenant, c.Payment, c.Account, c.Amount, c.Fingerprint, p.Receipt))! == 1;
    }

    internal static async Task<Dictionary<(long, long), decimal>> Balances()
    {
        await using var db = new NpgsqlConnection(Connection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("""SELECT "TenantId","Id","Balance" FROM "MeterAccount" """, db);
        await using var reader = await query.ExecuteReaderAsync();
        var result = new Dictionary<(long, long), decimal>();
        while (await reader.ReadAsync()) result.Add((reader.GetInt64(0), reader.GetInt64(1)), reader.GetDecimal(2));
        return result;
    }

    internal static async Task<List<object>> Reconcile(Dictionary<(long, long), decimal> opening, List<Payment> expected)
    {
        var totals = await Balances();
        Check(totals.Count == opening.Count, "账户集合");
        foreach (var (key, start) in opening)
        {
            decimal value = start;
            foreach (var item in expected.Where(x => (x.Tenant, x.Request.Account) == key).OrderBy(x => x.Receipt))
            {
                value += item.Request.Amount;
                Check(value == item.Receipt, "账户流水余额连续");
            }
            Check(totals[key] == value, "期末余额");
        }
        await using var db = new NpgsqlConnection(Connection);
        await db.OpenAsync();
        var notices = new Dictionary<(long, string), IntegrationEnvelope>();
        await using (var query = new NpgsqlCommand("""SELECT "Content" FROM cap.published""", db))
        await using (var rows = await query.ExecuteReaderAsync())
            while (await rows.ReadAsync())
            {
                using var content = JsonDocument.Parse(rows.GetString(0));
                var msg = content.RootElement.EnumerateObject().Single(k => k.Name.Equals("value", StringComparison.OrdinalIgnoreCase))
                    .Value.Deserialize<IntegrationEnvelope>(JsonSerializerOptions.Web)!;
                Check(msg.Source == "meters" && msg.Topic == "water.credited.v1", "逻辑消息来源");
                notices.Add((msg.TenantId!.Value, msg.CorrelationId), msg);
            }
        var planned = expected.ToDictionary(p => (p.Tenant, p.Request.Payment));
        Check(planned.Count == notices.Count && notices.Values.Select(x => x.MessageId).Distinct().Count() == planned.Count,
            "逐笔唯一消息");
        var facts = new List<object>();
        await using var sql = new NpgsqlCommand("""
            SELECT l."TenantId",l."Payment",l."Account",l."Amount",l."Receipt",d."Id",d."Message",r."Message",
                a.fingerprint,v.id,v.result,a.instruction
            FROM "Posting" l
            JOIN "Projection" d USING ("TenantId","Payment","Account","Amount")
            JOIN "Projection" r USING ("TenantId","Payment","Account","Amount")
            JOIN meter_ack a ON a.tenant=l."TenantId" AND a.payment=l."Payment" AND a.instruction=d."Id" AND a.amount=l."Amount"
            LEFT JOIN meter_review v ON v.tenant=l."TenantId" AND v.payment=l."Payment"
            WHERE d."Kind"='device' AND r."Kind"='report' AND d."Balance"=l."Receipt" AND r."Balance"=l."Receipt"
            ORDER BY 1,2
            """, db);
        await using (var rows = await sql.ExecuteReaderAsync())
            while (await rows.ReadAsync())
            {
                var tenant = rows.GetInt64(0);
                var number = rows.GetString(1);
                var charge = new Charge(rows.GetInt64(2), number, rows.GetDecimal(3));
                var receipt = rows.GetDecimal(4);
                var msg = notices[(tenant, number)];
                Check(planned[(tenant, number)] == new Payment(tenant, charge, receipt) &&
                    msg.Data.Deserialize<Credited>() == new Credited(number, charge.Account, charge.Amount, receipt) &&
                    rows.GetGuid(6) == msg.MessageId && rows.GetGuid(7) == msg.MessageId &&
                    rows.GetString(8) == charge.Fingerprint, "账务、通知、指令、报表及设备凭证 " + number);
                facts.Add(new { tenant, number, charge.Account, charge.Amount, receipt, current = totals[(tenant, charge.Account)],
                    msg.MessageId, instruction = rows.GetGuid(5), report = 1, ack = 1,
                    ackInstruction = rows.GetGuid(11), reportMessage = rows.GetGuid(7),
                    review = rows.IsDBNull(9) ? null : rows.GetGuid(9).ToString(), result = rows.IsDBNull(10) ? null : rows.GetString(10) });
            }
        Check(facts.Count == planned.Count && (bool)(await Sql("""
            SELECT (SELECT count(*) FROM "Posting")=$1 AND (SELECT count(*) FROM "Projection")=2*$1
                AND (SELECT count(*) FROM meter_ack)=$1
            """, planned.Count))!, "缺少或额外业务行");
        return facts;
    }
}
