"""按实际测试名核对隔离复验结果，缺少必验引擎时继续其他组合并以状态 2 结束。"""
import argparse
from datetime import datetime, timezone
from acceptance import save as atomic_save, source, validate
from candidate_version import version
from candidate_evidence import archived
from compare_water import compare
from verify_metrics import check_contention, summarize
from regression import regression, check_docs, baseline
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET


parser = argparse.ArgumentParser()
parser.add_argument("--tier", choices=("integration", "release"), help="只运行隔离集成或本地发布验证，均不授予正式交接资格")
tier = parser.parse_args().tier
root = Path(__file__).resolve().parents[1]
output = root / "artifacts/acceptance" / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S.%fZ")
output.mkdir(parents=True)
env = {k: v for k, v in os.environ.items() if not k.startswith("NEXDDD_") or k == "NEXDDD_HISTORY_FEED"}
env["NEXDDD_TEST_RESULTS"] = str(output / "base")
head, changes = source()
summary = {"stages": {}, "pending": [], "complete": False, "head": head, "sourceChanges": changes}


def save():
    atomic_save(output, summary)


save()


def run(stage, *command):
    print(f"开始 {stage}", flush=True)
    result = subprocess.run(command, cwd=root, env=env)
    summary["stages"][stage] = result.returncode
    save()
    if result.returncode:
        raise SystemExit(f"{stage} 执行失败，退出码 {result.returncode}")


def inspect(stage):
    results = {}
    for trx in (output / stage).glob("*.trx"):
        for row in ET.parse(trx).findall(".//{*}UnitTestResult"):
            name, status = row.attrib["testName"], row.attrib["outcome"]
            if status not in {"Passed", "NotExecuted"} or name in results:
                raise SystemExit(f"{stage} 测试失败或重名 {name}")
            results[name] = status
    if not results:
        raise SystemExit(f"{stage} 没有测试结果")
    summary[stage] = dict(sorted(results.items()))
    save()
    return results


def suite(stage, project, *wrapper):
    prefix = f"NexDDD.{project}.Tests"
    expected = {name for name in base if name.startswith(prefix + ".")}
    if not expected:
        raise SystemExit(f"{stage} 在常规测试中缺少对应项目")
    run(stage, *wrapper, "dotnet", "test", "tests/" + prefix, "-m:1", "-c", "Release", "--no-build",
        "--logger", "trx", "--results-directory", output / stage)
    actual = inspect(stage)
    if expected != actual.keys() or set(actual.values()) != {"Passed"}:
        bad = (expected ^ actual.keys()) | {name for name, status in actual.items() if status != "Passed"}
        raise SystemExit(f"{stage} 用例存在缺失、跳过或失败 {sorted(bad)}")
    print(f"{stage} 共 {len(actual)} 项通过", flush=True)


print("本轮结果目录", output, flush=True)
check_docs()
summary["regressionBaseline"] = baseline.name
if tier is None:
    try:
        archived(root)
    except ValueError as error:
        summary["pending"].append(str(error))
        save()
        print(error, flush=True)
        sys.exit(2)
else:
    summary["tier"] = tier
    save()
run("matrix", sys.executable, "eng/verify_matrix.py")
run("base", "bash", "eng/verify.sh")
base = inspect("base")
for project in ["Architecture", "Core", "Web", "Snowflake", "Redis", "Database", "Messaging"]:
    if not any(name.startswith(f"NexDDD.{project}.Tests.") for name in base):
        raise SystemExit(f"常规套件缺少 {project}")
for test, result in base.items():
    if result == "NotExecuted" and not test.startswith(("NexDDD.Database.", "NexDDD.Messaging.", "NexDDD.Redis.")):
        raise SystemExit(f"有未执行的常规测试 {test}")
for engine in ["postgres", "sqlserver", "mysql"]:
    if engine == "sqlserver" and env.get("ACCEPT_EULA") != "Y":
        summary["pending"].append("SQL Server 隔离实测缺少许可确认")
        save()
        continue
    suite(engine, "Database", "bash", "eng/with-database.sh", engine)
    run("template-" + engine, "bash", "eng/with-database.sh", engine, "python3", "eng/verify_database_template.py")
suite("redis", "Redis", "bash", "eng/with-redis.sh", "bash", "eng/with-database.sh", "postgres")
suite("cap", "Messaging", "bash", "eng/with-messaging.sh", "bash", "eng/with-redis.sh")
summary["added"] = regression(summary, sql_pending=env.get("ACCEPT_EULA") != "Y")
save()
candidate = output / "packages"
if tier:
    # 复用完整用例集合和逐项比对。分层验证即使通过也不能冒充历史升级或正式交接。
    if tier == "release":
        run("cleanPackages", sys.executable, "eng/verify_release.py", "--clean-only", "--run", candidate)
    if summary["pending"]:
        print(*summary["pending"], sep="\n")
        sys.exit(2)
    summary["tierPassed"] = True
    save()
    print(f"{tier} 验证通过。历史升级与正式交接需单独验收。")
    sys.exit(0)

run("packages", sys.executable, "eng/verify_release.py", "--run", candidate)
summary["packages"] = json.loads((candidate / "packages.json").read_text())
summary["checksums"] = summary["packages"]["sha256"]
save()
run("onboarding", sys.executable, "eng/verify_onboarding.py", output / "onboarding.json", candidate)
summary["onboarding"] = json.loads((output / "onboarding.json").read_text())
save()
run("water", sys.executable, "eng/verify_water.py", "functional", output / "water.json", "--packages", candidate)
summary["water"] = json.loads((output / "water.json").read_text())
summary["waterDependencies"] = json.loads((output / "water.dependencies.json").read_text())
save()
run("limits", sys.executable, "eng/verify_water.py", "limits", output / "limits.json", "--packages", candidate)
summary["limits"] = json.loads((output / "limits.json").read_text())
save()
run("registry", sys.executable, "eng/registry_cost.py", output / "registry.json", "--packages", candidate)
summary["registry"] = json.loads((output / "registry.json").read_text())
save()
run("unique", sys.executable, "eng/verify_water.py", "unique", output / "unique.json", "--packages", candidate)
summary["unique"] = json.loads((output / "unique.json").read_text())
save()
run("pilot", "bash", "eng/run-pilot.sh", output / "pilot.json")
summary["pilot"] = json.loads((output / "pilot.json").read_text())
save()
for mode in ["concurrency", "recovery"]:
    run(mode, "bash", "eng/run-pilot.sh", mode, output / f"{mode}.json")
    summary[mode] = json.loads((output / f"{mode}.json").read_text())
    save()
run("handoffGuard", sys.executable, "eng/test_candidate.py")
run("migration", "bash", "eng/rehearse-migration.sh")
run("metrics", "bash", "eng/run-pilot.sh", "metrics", output / "metrics.json")
try:
    summary["metrics"] = summarize(output / "metrics.json")
    check_contention(summary["metrics"])
except (OSError, KeyError, ValueError) as error:
    summary["pending"].append("计量证据异常 " + str(error))
    save()
    raise
save()
run("comparison", sys.executable, "eng/verify_water.py", "comparison", output / "comparison.jsonl", "--packages", candidate)
summary["comparison"] = compare(output / "comparison.jsonl")
save()
if summary["pending"]:
    print("未完成验收。", *summary["pending"], flush=True)
    sys.exit(2)
validate(output, summary, version)
summary["complete"] = True
save()
print("本轮自动化复验全部通过。评审仍须核对性能基线、迁移风险和适用组合。")
