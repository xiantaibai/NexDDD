"""检查每档每轮的原始计量，使用最近秩算法独立计算各段分位数。"""
from collections import Counter
import gzip
import hashlib
import json
import math
from pathlib import Path
import sys


def percentiles(values):
    ordered = sorted(values)
    if not all(math.isfinite(x) and x >= 0 for x in ordered):
        raise ValueError("计时无效")
    return {f"p{n}": round(ordered[math.ceil(len(ordered) * n / 100) - 1], 4) for n in (50, 95, 99)}


def queue_profile(samples):
    """从同一笔交易的时间点计算各段分位数，拒绝丢失排队观测、越界耗时和混入多次执行的样本。"""
    for sample in samples:
        values = [sample.get(key) for key in ("permit", "queue", "transaction", "commands")]
        if not all(type(v) in (int, float) and math.isfinite(v) and v >= 0 for v in values):
            raise ValueError("入账阶段耗时无效")
        permit, wait, transaction, commands = values
        if (type(sample.get("queueSamples")) is not int or sample["queueSamples"] != 1
                or not wait <= permit <= sample["commit"] <= sample["returned"]
                or not 0 < transaction <= sample["returned"] - permit + 1
                or not 0 < commands <= sample["returned"] + 1):
            raise ValueError("单实例入账必须取得一次许可，事务和命令耗时应在入账窗口内")
    return dict(beforeQueue=percentiles(s["permit"] - s["queue"] for s in samples),
                queue=percentiles(s["queue"] for s in samples),
                afterQueue=percentiles(s["returned"] - s["permit"] for s in samples),
                transaction=percentiles(s["transaction"] for s in samples),
                commands=percentiles(s["commands"] for s in samples))


def summarize(path, *, verify=False):
    rounds = json.loads(path.read_text())
    if not isinstance(rounds, list) or len(rounds) != 18:
        raise ValueError("需要六档各三轮原始计量")
    results = []
    ids = set()
    # 历史归档没有排队和 CPU 字段。一旦采集新指标，六档和全部轮次必须完整。
    measured = any("cpuMs" in r or any("queue" in s or "permit" in s for s in r["samples"]) for r in rounds)
    for hot in (False, True):
        for width in (1, 8, 32):
            group = [r for r in rounds if r["hot"] == hot and r["width"] == width]
            if sorted(r["round"] for r in group) != [1, 2, 3]:
                raise ValueError("缺轮或重复")
            samples = [x for r in group for x in r["samples"]]
            if len(samples) < 1000 or any(not r["samples"] or r["elapsedMs"] <= 0 for r in group):
                raise ValueError("样本不足，保留已测原始记录")
            for sample in samples:
                if sample["number"] in ids or not (0 < sample["commit"] <= sample["returned"] <= sample["end"] and
                        0 < sample["device"] <= sample["receipt"] <= sample["end"] and
                        0 < sample["report"] <= sample["end"] and 0 <= sample["retries"] <= 64):
                    raise ValueError(f"重复样本或阶段顺序错误 {sample['number']}")
                ids.add(sample["number"])
            if len({x["account"] for x in samples}) != (1 if hot else 32):
                raise ValueError("分散或热点账户不匹配")
            sql = Counter()
            for r in group:
                sql.update(r["sql"])
            if sql["verification"] != len(samples)*3 or sql["meter"] != len(samples):
                raise ValueError(f"验证 SQL 数量不符 {sql}")
            metrics = {field: percentiles(x[field] for x in samples) for field in
                       ("commit", "returned", "device", "report", "receipt", "meterWrite", "verify", "end")}
            def total(key):
                return sum(r[key] for r in group)
            extra = {}
            if measured:
                metrics.update(queue_profile(samples))
                if not all(type(r.get("cpuMs")) in (int, float) and math.isfinite(r["cpuMs"])
                           and r["cpuMs"] > 0 for r in group):
                    raise ValueError("缺少有效的进程 CPU 时间")
                extra["cpuMsPerPayment"] = round(total("cpuMs") / len(samples), 4)
            if total("unknown") or total("errors"):
                raise ValueError("存在未决或错误")
            results.append(dict(hot=hot, concurrency=width, warmup=group[0]["warmup"], count=len(samples),
                                rounds=[len(r["samples"]) for r in group], ms=metrics, elapsedMs=total("elapsedMs"),
                                perSecond=round(1000*len(samples)/total("elapsedMs"), 3), sql=sql,
                                allocatedBytes=total("allocated"), rollbackConflicts=sum(s["retries"] for s in samples),
                                deliveryRetries=total("deliveryRetries"), errors=total("errors"), unknown=total("unknown"),
                                noticeProbesMs=[r["noticeMs"] for r in group], **extra))
    archive = path.with_suffix(".json.gz")
    if verify:
        if gzip.decompress(archive.read_bytes()) != path.read_bytes():
            raise ValueError("压缩计量与原始记录不一致")
    else:
        archive.write_bytes(gzip.compress(path.read_bytes(), mtime=0))
    return dict(profiles=results, raw=archive.name, sha256=hashlib.sha256(archive.read_bytes()).hexdigest())


def check_contention(summary):
    """校验单写入宿主的并发回滚与每笔交易的 SQL 预算，历史归档仍能独立读取。"""
    for profile in summary["profiles"]:
        count = profile["count"]
        sql = profile["sql"]
        label = f"热点={profile['hot']} 并发={profile['concurrency']}"
        if profile["rollbackConflicts"] != 0:
            raise ValueError(f"{label} 同一宿主出现竞争回滚，请检查账户分区和排队顺序")
        # 每笔入账及两组消费各有一对事务边界，另留每笔一条给后台事务控制语句。
        if not 0 < sql.get("transaction", 0) <= 7 * count:
            raise ValueError(f"{label} 事务 SQL 缺失或超过每笔 7 条，请检查保存点及重试")
        # 每笔四次幂等申请与完成，另有一条审计写入。此处计数为数据库语句，不能推算网络包数。
        if not 0 < sql.get("framework", 0) <= 9 * count:
            raise ValueError(f"{label} 框架 SQL 缺失或超过每笔 9 条，请检查幂等占位及审计写入")


def verify_wave(row):
    """核对单批的并发上限、入账时序、命令预算和两组消费凭据，错误样本不得计入吞吐。"""
    samples = row["samples"]
    limit = row["limit"]
    if len(samples) != 32 or {s["account"] for s in samples} != set(range(102, 134)):
        raise ValueError("必须同时处理 32 个不同的测试账户")
    resource = row["resources"]
    elapsed = resource["elapsedMs"]
    if not (0 <= row["gcPauseMs"] <= elapsed + 1 and resource["rss"] > 0 and resource["threads"] > 0
            and resource["allocated"] > 0 and resource["cpuMs"] >= 0 and resource["threadQueue"] >= 0):
        raise ValueError("进程资源或暂停采样异常")
    intervals = []
    for sample in samples:
        if sample["number"] != f"spread-{row['round']}-{limit}-{sample['account']-102}":
            raise ValueError("付款号与轮次、档位或账户不符")
        if not (0 <= sample["scheduled"] <= sample["admitted"] <= sample["permit"] <= sample["commit"]
                <= sample["posted"] <= sample["returned"] <= sample["receipt"] <= sample["end"] <= elapsed + 1
                and 0 < sample["device"] <= sample["receipt"] and 0 < sample["report"] <= sample["end"]):
            raise ValueError("分散入账阶段顺序错误")
        if (sample["retries"] != 0 or sample["commandCount"] != 5 or sample["opens"] != 2
                or sample["queueSamples"] != 1 or sample["flushSamples"] != 1):
            raise ValueError("分散交易缺少观测、发生回滚或超出数据库预算")
        if not (0 <= sample["queue"] <= sample["permit"] - sample["admitted"] + 1
                and 0 <= sample["openMs"] <= sample["posted"] - sample["admitted"] + 1
                and 0 < sample["outsideMs"] <= sample["commands"] <= sample["posted"] - sample["admitted"] + 1
                and 0 < sample["commitMs"] <= sample["transaction"] <= sample["posted"] - sample["permit"] + 1
                and 0 <= sample["flushMs"] <= sample["posted"] - sample["commit"] + 1):
            raise ValueError("分段耗时超过所属入账阶段")
        if not limit and sample["scheduled"] != sample["admitted"]:
            raise ValueError("直接放行档不得有入口等待")
        intervals.extend(((sample["admitted"], 1), (sample["posted"], -1)))
    active = 0
    for _, delta in sorted(intervals):
        active += delta
        if not 0 <= active <= (limit or 32):
            raise ValueError("同时执行的请求数超过入口许可上限")


def spread(rows):
    """单独报告首批冷启动。轮换四档的相对位置，保留全部稳态交易及其最慢批次的进程信息。"""
    limits = (0, 12, 16, 24)
    if len(rows) != 197 or rows[-1].get("completed") is not True:
        raise ValueError("分散账户对照未正常结束或批次数不足")
    end = rows[-1]
    if (type(end.get("parallelSend")) is not bool or end["rounds"] != 48 or end["count"] != 6272 or end["errors"] or end["unknown"]
            or end["retries"] != rows[-2]["retries"]):
        raise ValueError("总笔数或最终消费结果不符")
    retries = 0
    for index, row in enumerate(rows[:-1]):
        cycle, offset = divmod(index, len(limits))
        if ((row["round"], row["offset"], row["limit"]) != (cycle, offset, limits[(cycle + offset) % 4])
                or row["retries"] < retries):
            raise ValueError("缺少轮次、限额未轮换或重试计数倒退")
        verify_wave(row)
        retries = row["retries"]

    # 只在同一笔上计算差值，提交、命令和事务存在包含关系，不能把它们加到总耗时上。
    def stages(samples):
        return dict(scheduled=percentiles(s["scheduled"] for s in samples),
                    admission=percentiles(s["admitted"] - s["scheduled"] for s in samples),
                    processing=percentiles(s["posted"] - s["admitted"] for s in samples),
                    afterCommit=percentiles(s["posted"] - s["commit"] for s in samples),
                    **{key: percentiles(s[key] for s in samples) for key in
                       ("returned", "end", "openMs", "queue", "transaction", "outsideMs", "commands",
                        "commitMs", "flushMs")})

    result = []
    for limit in limits:
        waves = [r for r in rows[4:-1] if r["limit"] == limit]
        samples = [s for r in waves for s in r["samples"]]
        worst = max(waves, key=lambda r: max(s["returned"] for s in r["samples"]))
        elapsed = sum(r["resources"]["elapsedMs"] for r in waves)
        result.append(dict(limit=limit, count=len(samples), ms=stages(samples),
                           perSecond=round(len(samples) * 1000 / elapsed, 2),
                           cpuMsPerPayment=round(sum(r["resources"]["cpuMs"] for r in waves) / len(samples), 3),
                           worst=dict(round=worst["round"], gcPauseMs=worst["gcPauseMs"],
                                      resources=worst["resources"],
                                      sample=max(worst["samples"], key=lambda s: s["returned"]))))
    return dict(parallelSend=end["parallelSend"], coldStart=stages(rows[0]["samples"]),
                profiles=result, count=end["count"], retries=retries)


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "spread":
        raw = Path(sys.argv[2]).read_text(encoding="utf-8-sig").splitlines()
        summary = spread([json.loads(line) for line in raw])
    else:
        summary = summarize(Path(sys.argv[1]))
        check_contention(summary)
    print(json.dumps(summary, indent=2, allow_nan=False))
