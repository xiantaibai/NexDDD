"""复验命令、查询、事件和本地 HTTP，保留原始数据，按完整轮次的中位数判断回归。"""
import argparse
import csv
import json
import math
import os
from pathlib import Path
from statistics import median
import subprocess

root = Path(__file__).resolve().parents[1]
project = root / "benchmarks/NexDDD.DispatchBenchmarks"
shared = {"shared-command", "shared-query", "fresh-command", "fresh-query", "validated-command"}
cases = {
    "core": (5, {"Nex-" + name for name in shared | {"audit", "policy", "event"}}),
    "matched": (5, {prefix + name for prefix in ("Nex-", "MediatR-") for name in shared}),
    "events": (8, {f"{prefix}-{n}" for prefix in ("Nex", "MediatR") for n in (0, 1, 4)}),
    "cost": (8, {"boundary", "token-cas", "token-cas-flow", "sources-1", "sources-64", "after-save-1", "after-save-16"}),
    "paired": (7, {"Nex", "MediatR"}),
}
# 给运行时补丁保留少量空间，避免一次多余的容器缓存扩容悄悄进入请求路径。
limits = {"core/Nex-shared-command": 200, "core/Nex-shared-query": 88,
          "core/Nex-fresh-command": 700, "core/Nex-fresh-query": 536, "core/Nex-event": 340,
          "events/Nex-0": 0, "events/Nex-1": 128, "events/Nex-4": 128}


# <summary>拒绝缺项、重复轮次、无穷数和无效吞吐，将不同工具输出的 CPU 时间统一为微秒。</summary>
def read(path, mode):
    rounds, required = cases[mode]
    grouped = {case: {} for case in required}
    with path.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            case = row.get("case", row.get("method"))
            index = int(row["round"])
            if case not in required or index not in range(1, rounds + 1) or index in grouped[case]:
                raise ValueError(f"{mode} 未知场景或重复轮次 {case} {index}")
            metrics = dict(ops_s=float(row.get("ops_s", row.get("rps"))),
                           bytes_op=float(row.get("bytes_op", row.get("precise_bytes"))),
                           cpu_us=float(row["cpu_us"]) if "cpu_us" in row else float(row["cpu_ns"]) / 1000)
            if mode == "paired":
                if int(row["parallel"]) != 32:
                    raise ValueError("HTTP 并发度变化，需单独审核")
                metrics.update({k: float(row[k]) for k in ("p50_ms", "p95_ms", "p99_ms", "ws_end_mib")})
            if (any(not math.isfinite(v) or v < 0 for v in metrics.values()) or metrics["ops_s"] <= 0
                    or int(row["count"]) <= 0 or not math.isclose(int(row["count"]) / float(row["seconds"]),
                                                                metrics["ops_s"], rel_tol=0.001)):
                raise ValueError(f"{mode}/{case} 计量异常")
            grouped[case][index] = metrics
    result = {}
    for case, runs in sorted(grouped.items()):
        if len(runs) != rounds:
            raise ValueError(f"{mode}/{case} 需要 {rounds} 轮，实有 {len(runs)} 轮")
        result[f"{mode}/{case}"] = {k: median(r[k] for r in runs.values()) for k in runs[1]}
    return result


# <summary>固定场景检查分配上限，同机基线额外检查吞吐、分配与 CPU，外部对照不参与框架判定。</summary>
def compare(current, previous=None):
    if previous is not None and current.keys() != previous.keys():
        raise ValueError("基线场景不匹配")
    errors = []
    for key, values in current.items():
        if values["bytes_op"] > limits.get(key, math.inf):
            errors.append(f"{key} 超过分配预算 {limits[key]} B")
        if previous is None or "MediatR" in key or key.startswith("cost/"):
            continue
        base = previous[key]
        if values["ops_s"] < base["ops_s"] * 0.85:
            errors.append(f"{key} 吞吐下降超过 15%")
        if values["cpu_us"] > base["cpu_us"] * 1.2 + 0.015:
            errors.append(f"{key} 每次调用的 CPU 成本上升")
        if values["bytes_op"] > base["bytes_op"] * 1.05 + 8:
            errors.append(f"{key} 每次调用的托管分配上升")
    if errors:
        raise ValueError("；".join(errors))


# <summary>在独立目录保存原始样本与摘要，支持复核已有文件，不能用空输出覆盖基线。</summary>
def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("--baseline", type=Path, help="同机同配置的上一份 summary.json")
    parser.add_argument("--review", action="store_true", help="仅核对目录中已有的五组原始数据")
    args = parser.parse_args()
    out = args.output.resolve()
    previous = json.loads(args.baseline.read_text(encoding="utf-8")) if args.baseline else None
    if not args.review:
        out.mkdir(parents=True, exist_ok=False)
        subprocess.run(["dotnet", "build", project, "-c", "Release", "-m:1"], check=True, cwd=root)
    results = {}
    for mode in cases:
        data = out / f"{mode}.csv"
        if not args.review:
            with data.open("xb") as output, (out / f"{mode}.log").open("xb") as log:
                # 使用应用宿主启动，HTTP 负载端会再启动独立的服务进程。
                binary = "NexDDD.DispatchBenchmarks" + (".exe" if os.name == "nt" else "")
                # HTTP 基准固定服务端 GC 的堆布局，避免动态调整时跨窗口分配计数倒退。
                env = dict(os.environ, DOTNET_GCDynamicAdaptationMode="0") if mode == "paired" else None
                if env is not None:
                    log.write(b"DOTNET_GCDynamicAdaptationMode=0\n")
                    log.flush()
                subprocess.run([project / "bin/Release/net10.0" / binary, mode], env=env,
                               cwd=root, stdout=output, stderr=log, check=True, timeout=240)
        results.update(read(data, mode))
    (out / "summary.json").write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    compare(results, previous)
    print(f"分发基准已验证 {len(results)} 个场景，原始数据及中位数位于 {out}")


if __name__ == "__main__":
    main()
