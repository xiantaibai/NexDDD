"""独立核对多进程原始样本与长测窗口，输出可比较的阶段耗时、资源和竞争证据。"""
import argparse
import json
import math
from pathlib import Path
from statistics import median
from verify_metrics import percentiles


def require(valid, label):
    """输入不足或断言不成立时拒绝生成通过的报告。"""
    if not valid:
        raise ValueError(label)


def expected(smoke):
    """生成固定的场景集合，缩小的冒烟矩阵不得作为正式矩阵。"""
    for nodes in ((2,) if smoke else (1, 2, 4)):
        for mode in ("command", "query", "database", "full"):
            for shape in (("spread",) if mode in ("command", "query") else ("spread", "mixed", "hot")):
                for width in ((8,) if smoke else (1, 8, 32, 64, 128, 256)):
                    yield nodes, mode, shape, width
        if nodes > 1:
            yield nodes, "full", "compete", 8 if smoke else 32


def resources(processes, operations):
    """汇总协调与活跃写入进程实测增量，工作集按进程取峰值，线程及连接池为十毫秒采样。"""
    for p in processes:
        require(p["elapsedMs"] > 0 and p["cores"] > 0 and p["threads"] > 0 and p["rss"] > 0
                and p["allocated"] >= 0 and p["cpuMs"] >= 0 and len(p["gc"]) == 3, "进程资源无效")
    return dict(cpuMsPerOp=round(sum(p["cpuMs"] for p in processes) / operations, 6),
                bytesPerOp=round(sum(p["allocated"] for p in processes) / operations, 2),
                gc=[sum(p["gc"][i] for p in processes) for i in range(3)],
                peakProcessRss=max(p["rss"] for p in processes),
                peakThreads=max(p["threads"] for p in processes),
                peakThreadQueue=max(p["threadQueue"] for p in processes),
                poolObserved=all(p["poolObserved"] for p in processes),
                peakBusy=max(p["busyConnections"] for p in processes),
                peakPoolPending=max(p["poolPending"] for p in processes))


def check_cost(sample):
    """核对单笔预算。首次占位和业务事务各取一次连接，确认冲突后还须独立释放原占位。"""
    retries = sample["Rollbacks"]
    require(0 < sample["Commands"] <= 5 + 4 * retries, "EF 命令超出入账预算")
    require(0 < sample["Opens"] <= 2 + 3 * retries, "连接打开次数超出入账预算")


def profile(row, seen):
    """逐个请求检查实际节点、热度、阶段顺序、回滚和驱动命令，检查所有波次均达到声明的并发宽度。"""
    nodes, mode, shape, width = (row[k] for k in ("nodes", "mode", "shape", "width"))
    count = max(32, width)
    pure = mode in ("command", "query")
    n = count * (512 if pure else 1)
    pids = set(row["pids"])
    require(len(pids) == len(row["pids"]) == nodes and row["host"]["pid"] not in pids and row["elapsedMs"] > 0,
            "节点或时间不符")
    require(len(row["rounds"]) * width == row["count"] == count and row["operations"] == n, "样本数量不符")
    processes = [row["host"]]
    samples, ends = [], []
    for wave in row["rounds"]:
        orders = {o["Number"]: o for o in wave["orders"]}
        require(len(orders) == width == len(wave["orders"]) and set(orders) == set(wave["end"])
                and not seen.intersection(orders), "付款号重复或缺少回执")
        seen.update(orders)
        for index, order in enumerate(wave["orders"], len(samples)):
            hot = shape in ("hot", "compete") or shape == "mixed" and index % 5 != 4
            require(order["Account"] == (101 if hot else 102 + index % 32) and order["Amount"] == 1, "负载分布错误")
        actual = set()
        for result in wave["results"]:
            p = result["Process"]
            require(p["pid"] in pids and p["pid"] not in actual and result["Samples"], "写入进程不匹配")
            actual.add(p["pid"])
            processes.append(p)
            for r in result["Samples"]:
                number = r["Number"]
                order = orders.pop(number)
                if not pure and shape != "compete":
                    require(p["pid"] == row["pids"][(11400714819323198485 + order["Account"]) % nodes], "路由偏离")
                end = wave["end"][number]
                require(r["Status"] == "ok" and 0 < r["Returned"] <= end and r["Rollbacks"] >= 0, "回执异常")
                if not pure:
                    check_cost(r)
                    require(0 < r["Commit"] <= r["Returned"] and r["Balance"] > 200 and
                            min(r["Commands"], r["Opens"], r["Transactions"]) > 0, "持久化计量缺失")
                else:
                    require(r["Commands"] == r["Opens"] == r["Rollbacks"] == 0, "纯分发出现数据库操作")
                ends.append(end)
                samples.append(r)
        require(not orders, "存在未返回的订单")
        if shape == "compete":
            require(len(actual) == nodes, "竞争组未跨实例写同一账户")
    rolled = sum(s["Rollbacks"] for s in samples)
    require(shape == "compete" or rolled == 0, "按账户分区后仍出现回滚")
    if mode == "full":
        require(row["statements"].get("meter") == count and row["statements"].get("verification") == count * 3,
                "缺失逐笔设备和报表核实")
    runtime = resources(processes, n)
    if not pure:
        require(all(p["poolObserved"] for p in processes[1:]), "未观察到写入端的连接池")
    ms = {k: percentiles(s[k] for s in samples) for k in
          ("Admission", "OpenMs", "CommandMs", "Transactions", "Commit", "Returned")}
    ms["end"] = percentiles(ends)
    return dict(nodes=nodes, mode=mode, shape=shape, width=width, operations=n, count=count,
                perSecond=round(n * 1000 / row["elapsedMs"], 3), ms=ms, rollbacks=rolled,
                retries=row["retries"], commands=sum(s["Commands"] for s in samples),
                opens=sum(s["Opens"] for s in samples), runtime=runtime, sql=row["statements"])


def cluster(rows, smoke=False):
    """校验矩阵完整性、提交后断开响应与跨进程重放。预热和故障注入不计入吞吐量。"""
    require(len(rows) >= 3 and rows[-1].get("completed") is True and rows[-1]["smoke"] is smoke,
            "矩阵未完成或运行级别错误")
    finish, fault = rows[-1], rows[-2]
    require(finish["errors"] == finish["unknown"] == 0 and fault["failover"] and fault["winnerCount"] == 1
            and fault["changed"] == "Conflict" and fault["balance"] == 201 and fault["interrupted"] != fault["replayed"]
            and {fault["interrupted"], fault["replayed"]} <= set(rows[-3]["pids"]), "故障切换或幂等核对失败")
    required = list(expected(smoke))
    require([(r["nodes"], r["mode"], r["shape"], r["width"]) for r in rows[:-2]] == required,
            "矩阵缺项、重复或顺序不匹配")
    seen = set()
    profiles = [profile(r, seen) for r in rows[:-2]]
    # 每个实例档位的数据库和完整交易各有八笔预热，最后两笔验证同号竞争和进程中断。
    payments = sum(p["count"] for p in profiles if p["mode"] in ("full", "database"))
    require(finish["count"] == payments + 16 * (1 if smoke else 3) + 2, "实际对账总数不符")
    return dict(profiles=profiles, failover=fault, total=finish)


def check_timeline(row):
    """校验最慢批最后完成的一笔交易。驱动端连续阶段可以相加，排队、事务和命令等嵌套阶段不能重复累计。"""
    trace = row.get("slowest")
    stages = ("batchOffsetMs", "paymentMs", "deviceWaitMs", "deviceCheckMs", "reportWaitMs", "reportCheckMs")
    nested = ("queueMs", "transactionMs", "commandMs", "openMs")
    counts = ("queueSamples", "commands", "rollbacks", "threads", "pending")
    require(isinstance(trace, dict) and set(trace) == set(stages + nested + counts + ("batchSeconds", "gcPauseMs")),
            "最慢交易分段缺失或出现额外字段")
    require(all(type(v) in (int, float) and math.isfinite(v) and v >= 0 for v in trace.values())
            and all(type(trace[key]) is int for key in counts), "最慢交易包含无效耗时或计数")
    require(60 * (row["minute"] - 1) <= trace["batchSeconds"] < 60 * row["minute"]
            and trace["threads"] > 0 and trace["queueSamples"] > 0 and trace["commands"] > 0,
            "最慢批未落入目标窗口或缺少排队和数据库观测")
    # 预留一毫秒给时钟换算，窗口结束前还需完成本批核账，不能把差额归到消费端。
    require(sum(trace[key] for key in stages) <= row["maxMs"] + 1
            and trace["batchSeconds"] * 1000 + row["maxMs"] <= row["seconds"] * 1000 + 1
            and all(trace[key] <= trace["paymentMs"] + 1 for key in nested),
            "最慢交易分段超过入账、整批或窗口的耗时")


def soak(rows, expected_minutes=None):
    """核对连续分钟记录、累计笔数和资源趋势。短跑、缺窗、异常停机及未决交易均拒绝通过。"""
    require(rows and rows[-1].get("completed") is True, "长测未正常结束")
    minutes = rows[-1]["minutes"]
    windows = rows[:-1]
    require(expected_minutes is None or minutes == expected_minutes, "实际持续时间与指定时长不符")
    require(type(minutes) is int and 30 <= minutes <= 120 and len(windows) == minutes,
            "长测须包含连续的 30 至 120 个完整分钟窗口")
    previous = 0
    counters = [0] * 6
    for minute, row in enumerate(windows, 1):
        require(all(type(row.get(k)) is int and row[k] >= 0 for k in
                    ("minute", "batches", "count", "threads", "pending", "rss", "managed", "allocated", "retries"))
                and row["threads"] > 0 and len(row["gc"]) == 3
                and all(type(n) is int and n >= 0 for n in row["gc"])
                and all(type(row.get(k)) in (float, int) and math.isfinite(row[k])
                        for k in ("cpuMs", "seconds", "maxMs", "batchP95")), "缺少有效的线程、内存、回收或时间观测")
        actual = [row["cpuMs"], row["allocated"], row["retries"], *row["gc"]]
        require(all(a >= b for a, b in zip(actual, counters)), "累积资源计数回退")
        counters = actual
        require(row["minute"] == minute and 60 * minute <= row["seconds"] < 60 * (minute + 1)
                and row["errors"] == row["unknown"] == 0 and row["batches"] > 0
                and row["count"] == previous + 10 * row["batches"] and 0 < row["batchP95"] <= row["maxMs"]
                and row["rss"] > 0 and row["managed"] > 0, "窗口计数、耗时或资源异常")
        check_timeline(row)
        previous = row["count"]
    require(rows[-1]["count"] == previous and counters[0] > 0 and counters[1] > 0, "停机后计数或资源总量不符")
    first = median(x["rss"] for x in windows[:5])
    last = median(x["rss"] for x in windows[-5:])
    require(last <= 2 * first, "末五分钟工作集中位数超过最初五分钟的两倍，请复查保留对象")
    worst = max(windows, key=lambda x: x["maxMs"])
    return dict(minutes=minutes, count=previous, seconds=windows[-1]["seconds"],
                cpuMsPerOp=round(counters[0] / previous, 4), bytesPerOp=round(counters[1] / previous, 2),
                peakThreads=max(x["threads"] for x in windows), peakThreadQueue=max(x["pending"] for x in windows),
                peakManaged=max(x["managed"] for x in windows),
                firstFiveRss=first, lastFiveRss=last, worstBatch=worst["maxMs"],
                worstMinute=worst["minute"], slowest=worst["slowest"],
                peakRss=max(x["rss"] for x in windows), worstBatchP95=max(x["batchP95"] for x in windows),
                retries=windows[-1]["retries"], gc=windows[-1]["gc"], errors=0, unknown=0)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["cluster", "cluster-smoke", "soak"])
    parser.add_argument("path", type=Path)
    parser.add_argument("--minutes", type=int, help="要求长测严格匹配本轮计划时长，防止用短测替代两小时负载")
    args = parser.parse_args()
    raw = [json.loads(line) for line in args.path.read_text(encoding="utf-8-sig").splitlines()]
    if args.minutes is not None and args.mode != "soak":
        parser.error("--minutes 仅适用于 soak")
    result = soak(raw, args.minutes) if args.mode == "soak" else cluster(raw, args.mode == "cluster-smoke")
    print(json.dumps(result, ensure_ascii=False, indent=2, allow_nan=False))
