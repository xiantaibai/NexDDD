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


def summarize(path, *, verify=False):
    rounds = json.loads(path.read_text())
    if not isinstance(rounds, list) or len(rounds) != 18:
        raise ValueError("需要六档各三轮原始计量")
    results = []
    ids = set()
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
            if total("unknown") or total("errors"):
                raise ValueError("存在未决或错误")
            results.append(dict(hot=hot, concurrency=width, warmup=group[0]["warmup"], count=len(samples),
                                rounds=[len(r["samples"]) for r in group], ms=metrics, elapsedMs=total("elapsedMs"),
                                perSecond=round(1000*len(samples)/total("elapsedMs"), 3), sql=sql,
                                allocatedBytes=total("allocated"), rollbackConflicts=sum(s["retries"] for s in samples),
                                deliveryRetries=total("deliveryRetries"), errors=total("errors"), unknown=total("unknown"),
                                noticeProbesMs=[r["noticeMs"] for r in group]))
    archive = path.with_suffix(".json.gz")
    if verify:
        if gzip.decompress(archive.read_bytes()) != path.read_bytes():
            raise ValueError("压缩计量与原始记录不一致")
    else:
        archive.write_bytes(gzip.compress(path.read_bytes(), mtime=0))
    return dict(profiles=results, raw=archive.name, sha256=hashlib.sha256(archive.read_bytes()).hexdigest())


if __name__ == "__main__":
    print(json.dumps(summarize(Path(sys.argv[1])), indent=2))
