"""复算突发请求、资源和故障恢复证据，拒绝用限流返回值计算成功吞吐。"""
import argparse
import json
import math
from pathlib import Path

from verify_cluster import check_cost, require, resources
from verify_metrics import percentiles


def valid(value):
    """时间和资源值必须是有限的非负数，布尔值不能充当计量值。"""
    return type(value) in (int, float) and math.isfinite(value) and value >= 0


def batch(row, shape, width, round_no, balances):
    """按账户还原回执，拒绝必须发生在开连接前，预热也需要独立核对。"""
    require((row["shape"], row["width"], row["round"]) == (shape, width, round_no)
            and len(row["samples"]) == width, "并发档位、轮次或样本数不符")
    host = row["host"]
    require(valid(row["gcPauseMs"]) and valid(host["elapsedMs"]) and host["poolObserved"] is True
            and all(type(n) is int and n >= 0 for n in host["gc"])
            and all(valid(host[k]) for k in ("threads", "threadQueue", "poolPending", "busyConnections",
                                             "allocated", "rss", "cpuMs", "cores")), "运行时计量不完整")
    accepted, rejected = [], []
    for i, sample in enumerate(row["samples"]):
        account = 101 if shape == "hot" else 102 + i % 32
        require(sample["Account"] == account and valid(sample["Returned"]) and
                0 < sample["Returned"] <= host["elapsedMs"] and
                all(type(sample[k]) is int and sample[k] >= 0 for k in ("Commands", "Opens", "Rollbacks")),
                "账户、返回时间或命令计数错误")
        if sample["Balance"] is None:
            require(sample["End"] is None and not any(sample[k] for k in ("Commands", "Opens", "Rollbacks")),
                    "被拒绝的请求触发了业务操作")
            rejected.append(sample["Returned"])
        else:
            check_cost(sample)
            require(valid(sample["End"]) and sample["Returned"] <= sample["End"] <= host["elapsedMs"],
                    "消费核对早于入账或超过观测窗口")
            accepted.append(sample)
    # 同时到达的请求最多十二个在执行、六十四个等待。时限内未能执行的请求必须如实计入拒绝。
    require(min(width, 12) <= len(accepted) <= min(width, 76), "默认入口容量越界")
    for sample in sorted(accepted, key=lambda s: s["Balance"]):
        account = sample["Account"]
        balances[account] = balances.get(account, 200) + 1
        require(sample["Balance"] == balances[account], "回执余额不连续")
    runtime = resources([host], len(accepted))
    # 单批回归不能由其余两批稀释。十二笔预热启动了宿主首次编译和缓存，不纳入稳态分配预算。
    if width != 12:
        require(0 < runtime["bytesPerOp"] <= 1_600_000, "每笔完整交易进程分配超过 160 万字节")
    return accepted, rejected


def capacity(rows):
    """同档三批合并计算分位数，单独统计各批最后成功入账和全链路完成时刻。"""
    balances, profiles = {}, []
    require(len(rows) == 33 and rows[-1]["completed"] is True and
            rows[-1]["errors"] == rows[-1]["unknown"] == 0, "容量测试未完整停止或存在未决")
    it = iter(rows)
    for shape in ("spread", "hot"):
        batch(next(it), shape, 12, 1, balances)
        for width in (32, 64, 128, 256, 512):
            hosts, good, refused, write, finish, pauses = [], [], [], [], [], []
            for turn in range(1, 4):
                row = next(it)
                accepted, rejected = batch(row, shape, width, turn, balances)
                good.extend(accepted)
                refused.extend(rejected)
                hosts.append(row["host"])
                pauses.append(row["gcPauseMs"])
                write.append(max(s["Returned"] for s in accepted))
                finish.append(max(s["End"] for s in accepted))
            cost = resources(hosts, len(good))
            require(len(good) >= 3 * min(width, 64), "三批平均完成量低于默认容量基线")
            profiles.append(dict(shape=shape, width=width, accepted=len(good), rejected=len(refused),
                                 paymentMs=percentiles(s["Returned"] for s in good),
                                 endMs=percentiles(s["End"] for s in good),
                                 rejectMs=percentiles(refused) if refused else None,
                                 paymentsPerSec=round(1000 * len(good) / sum(write), 2),
                                 verifiedPerSec=round(1000 * len(good) / sum(finish), 2),
                                 gcPauseMs=sum(pauses), resources=cost))
    require(rows[-1]["count"] == sum(n - 200 for n in balances.values()), "停机笔数与余额不符")
    return dict(profiles=profiles, total=rows[-1])


def broker(rows):
    """要求先观察到真实积压和暂停，再接受恢复后的零积压记录。"""
    require(len(rows) == 2 and rows[0]["offline"] is True and rows[0]["backlog"] == [8, 16, 16]
            and rows[0]["limit"] == 16 and rows[0]["paused"] == 8 and rows[0]["retried"] == 16
            and valid(rows[0]["offlineMs"]) and rows[0]["offlineMs"] >= 6000,
            "未确认消息中断期间的积压及准入限制")
    after = rows[1]
    require(after["completed"] is True and after["count"] == after["published"] == 25
            and after["pending"] == after["errors"] == after["unknown"] == 0
            and valid(after["recoveryMs"]) and 0 < after["recoveryMs"] <= 60_000, "恢复超时、重复发布或存在未决")
    return dict(interruption=rows[0], recovery=after)


def rolling(rows):
    """从四个进程号重建两次节点轮换，再复核最终节点上的冲突和中断恢复。"""
    require(len(rows) == 4, "缺少滚动重启记录")
    first, second, fault, end = rows
    pids = (first["stopped"], first["survivor"], first["started"], second["started"])
    require(len(set(pids)) == 4 and all(type(n) is int and n > 0 for n in pids)
            and second["stopped"] == first["survivor"] and second["survivor"] == first["started"],
            "节点轮换顺序或进程号不符")
    require(all(row["written"] == row["replayed"] == 8 and row["replayCommits"] == 0 for row in rows[:2]),
            "轮换期间写入数不符或新进程重复入账")
    require(fault["failover"] is True and fault["winnerCount"] == 1 and fault["changed"] == "Conflict"
            and fault["interrupted"] == second["started"] and fault["replayed"] == first["started"]
            and fault["balance"] == 201 and end["completed"] is True and end["count"] == 20
            and end["errors"] == end["unknown"] == 0, "重启后故障切换或对账未通过")
    return dict(rotations=rows[:2], failover=fault, total=end)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    checks = dict(capacity=capacity, broker=broker, rolling=rolling)
    parser.add_argument("mode", choices=checks)
    parser.add_argument("path", type=Path)
    args = parser.parse_args()
    entries = [json.loads(line) for line in args.path.read_text(encoding="utf-8-sig").splitlines()]
    print(json.dumps(checks[args.mode](entries), ensure_ascii=False, indent=2, allow_nan=False))
