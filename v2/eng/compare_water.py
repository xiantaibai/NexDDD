"""核对配对轮次、完整请求分类和独立对账，再从原始样本计算两种策略的分位数。"""
from collections import Counter
import gzip
import json
import math
from pathlib import Path
import sys

from candidate_evidence import digest
from verify_metrics import percentiles

cases = [(shape, width) for shape in ("spread", "hot") for width in (1, 8, 32)] + [("mixed", 32)]
stages = ("Queue", "Transaction", "Commit", "Returned", "Device", "Report", "Ack", "SimulatedWrite", "Verify", "End")


def check(condition, message):
    if not condition:
        raise ValueError("comparison " + message)


def distribution(samples):
    return {k: percentiles(x[k] for x in samples) for k in stages}


def compare(path, *, verify=False):
    raw = path.read_bytes()
    archive = path.with_suffix(".jsonl.gz")
    if verify:
        check(gzip.decompress(archive.read_bytes()) == raw, "压缩数据不符")
    else:
        archive.write_bytes(gzip.compress(raw, mtime=0))
    records = [json.loads(line) for line in raw.splitlines()]
    check(len(records) == len(cases)*8, "缺少预热或测量轮次")
    profiles = []
    for index, (shape, width) in enumerate(cases):
        blocks = records[index*8:index*8+8]
        for round_no in range(4):
            pair = blocks[round_no*2:round_no*2+2]
            order = "AB" if (index+round_no) % 2 == 0 else "BA"
            check("".join(x["strategy"] for x in pair) == order, "运行顺序错误")
            size = 334 if round_no else max(10, width)
            for group in pair:
                check((group["shape"], group["width"], group["round"]) == (shape, width, round_no), "配对错误")
                rows = group["samples"]
                counts = Counter(s["Status"] for s in rows)
                check(group["count"] == size == len(rows) == counts["success"] and group["valid"] is True,
                      f"{shape}/{width} 第 {round_no} 轮请求或对账失败 {counts}")
                check(group["elapsed"] > 0 and group["sql"] > 0 and group["allocated"] > 0, "无效资源计量")
                for i, s in enumerate(rows):
                    account = 701 if shape == "hot" or shape == "mixed" and i % 2 == 0 else 702 + (i//2 if shape == "mixed" else i) % 32
                    request = s["Request"]
                    check(request["Account"] == account and request["Amount"] == 1 and
                          request["Payment"] == f"{shape}-{width:02}-{round_no}-{i:04}", "输入或账户分布不符")
                    check(0 <= s["VersionRetries"] <= 64 and s["Rollbacks"] >= s["VersionRetries"] and
                          0 <= s["Queue"] < s["Commit"] <= s["Returned"] <= s["End"] and
                          0 < s["Device"] <= s["Ack"] <= s["End"] and 0 < s["Report"] <= s["End"] and
                          0 < s["Transaction"] <= s["End"] and all(math.isfinite(s[x]) and s[x] >= 0 for x in stages),
                          "时序、回滚或实际重试不符")
            check([s["Request"] for s in pair[0]["samples"]] == [s["Request"] for s in pair[1]["samples"]], "非相同输入")
        for mode in ("A", "B"):
            rounds = [x for x in blocks if x["strategy"] == mode and x["round"]]
            seq = [s for x in rounds for s in x["samples"]]
            counts = Counter(s["Status"] for s in seq)
            def total(field):
                return sum(x[field] for x in rounds)
            profile = dict(shape=shape, width=width, strategy=mode, requests=len(seq),
                           outcomes={key: counts[key] for key in ("success", "rejected", "canceled", "failed", "unknown")},
                           rejectionRate=counts["rejected"]/len(seq), ms=distribution(seq),
                           versionRetries=sum(s["VersionRetries"] for s in seq),
                           rollbacks=sum(s["Rollbacks"] for s in seq), perSecond=round(len(seq)*1000/total("elapsed"), 3),
                           sql=total("sql"), checkSql=total("checkSql"), allocated=total("allocated"),
                           batchVerifyMs=total("batchVerifyMs"),
                           rounds=[dict(order=blocks.index(x)+1, ms=x["elapsed"], perSecond=round(334000/x["elapsed"], 2),
                                        returned=percentiles(s["Returned"] for s in x["samples"]),
                                        end=percentiles(s["End"] for s in x["samples"])) for x in rounds])
            if shape == "mixed":
                profile["cold"] = distribution([s for s in seq if s["Request"]["Account"] != 701])
                profile["hot"] = distribution([s for s in seq if s["Request"]["Account"] == 701])
            profiles.append(profile)
    return dict(profiles=profiles, raw=archive.name, sha256=digest(archive))


if __name__ == "__main__":
    print(json.dumps(compare(Path(sys.argv[1])), indent=2))
