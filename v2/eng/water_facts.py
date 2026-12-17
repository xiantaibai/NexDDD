"""只根据合成试点的输入验算已归档的交易。无数据库、时钟或交接副作用。"""
from uuid import UUID


def verify_facts(water, processes):
    # 各值为允许的账户和充值金额。换参竞争的先到方不确定，但不允许拼接两方参数。
    charges = {(11, "meter-100"): [(701, 100)], (22, "meter-100"): [(801, 30)],
               (11, "choice"): [(702, 40), (703, 50)], (11, "later"): [(701, 7)],
               (11, "merchant-B"): [(702, 12)]}
    charges.update({(11, f"hot-{i}"): [(704, 1)] for i in range(8)})
    writers = {(11, "lost"): [(701, 100)], (11, "unknown"): [(701, 10)]}
    writers.update({(11, f"{side}-{i}"): [(701, 1)] for side in ("left", "right") for i in range(8)})
    known = {(11, "meter-100"): 300, (11, "later"): 307, (11, "lost"): 300, (11, "unknown"): 310}
    identifiers = set()

    for group, record, expected in (("water", water, charges), ("limits", processes, writers)):
        rows = record.get("facts")
        if not isinstance(rows, list) or not all(isinstance(r, dict) for r in rows):
            raise ValueError(f"{group} facts 明细格式错误")
        linked = any("ackInstruction" in r or "reportMessage" in r for r in rows)
        seen, accounts = set(), {}
        for row in rows:
            tenant, number = row.get("tenant"), row.get("number")
            key = (tenant, number)
            if type(tenant) is not int or not isinstance(number, str) or key not in expected or key in seen:
                raise ValueError(f"{group} 租户 {tenant} 支付号 {number} tenant/number 重复或超出范围")
            seen.add(key)
        if expected.keys() != seen:
            raise ValueError(f"{group} 缺少 tenant/number {sorted(expected.keys() - seen)}")

        for row in rows:
            tenant, number, account = row.get("tenant"), row.get("number"), row.get("Account")
            key = (tenant, number)
            location = f"{group} 租户 {tenant} 支付号 {number} 账户 {account}"

            def require(ok, field):
                if not ok:
                    raise ValueError(f"{location} {field} 不匹配")

            def unique(value, field):
                try:
                    identifier = UUID(str(value))
                except ValueError:
                    raise ValueError(f"{location} {field} 格式错误") from None
                require(identifier.int and identifier not in identifiers, field)
                identifiers.add(identifier)

            amount = row.get("Amount")
            require(type(account) is int and type(amount) in (int, float) and (account, amount) in expected[key],
                    "Account/Amount")
            for name in ("receipt", "current"):
                require(type(row.get(name)) in (int, float), name)
            for name in ("report", "ack"):
                require(type(row.get(name)) is int and row[name] == 1, name)
            for name in ("MessageId", "instruction"):
                unique(row.get(name), name)
            # M9 只保留最终标识。新记录同时提供来自回执表与报表投影的关联值。
            if linked:
                require(row.get("ackInstruction") == row["instruction"], "instruction")
                require(row.get("reportMessage") == row["MessageId"], "MessageId")
            if key in ((11, "meter-100"), (11, "later")):
                matched = number == "meter-100"
                review = water["recovered" if matched else "manual"]
                require(row.get("review") == review.get("id"), "review")
                unique(row.get("review"), "review")
                require(row.get("result") == review.get("status") == ("Matched" if matched else "Manual"), "result")
                require(review.get("completed") is matched, "completed")
            else:
                for name in ("review", "result"):
                    require(name in row and row[name] is None, name)
            # 这些请求有明确的先后顺序，不能只检查余额连续性。
            if key in known:
                require(row["receipt"] == known[key], "receipt")
            accounts.setdefault((tenant, account), []).append(row)

        for (tenant, account), rows in accounts.items():
            # 仅适用本试点的正金额充值。扣费、冲正及退款必须改用持久流水序号或版本。
            balance = 200
            for row in sorted(rows, key=lambda x: x["receipt"]):
                balance += row["Amount"]
                if row["receipt"] != balance:
                    raise ValueError(f"{group} 租户 {tenant} 支付号 {row['number']} 账户 {account} receipt 不匹配")
            for row in rows:
                if row["current"] != balance:
                    raise ValueError(f"{group} 租户 {tenant} 支付号 {row['number']} 账户 {account} current 不匹配")
