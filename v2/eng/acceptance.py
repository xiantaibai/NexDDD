"""验收和本机交接共用同一组完成条件，进程中断时保留最后一份完整摘要。"""
import json
from pathlib import Path
import subprocess
from tempfile import NamedTemporaryFile

from compare_water import compare
from candidate_evidence import digest, history
from regression import regression
from verify_metrics import summarize

root = Path(__file__).resolve().parents[1]
required = {"matrix", "base", "postgres", "sqlserver", "mysql", "redis", "cap", "packages",
            "handoffGuard", "pilot", "migration", "onboarding", "concurrency", "recovery", "metrics", "water", "limits", "comparison"}


def source():
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    changed = subprocess.check_output(["git", "status", "--porcelain", "--", ".",
                                       "../docs/development/M8-onboarding.md"], cwd=root, text=True).splitlines()
    return head, changed


def save(run, summary):
    with NamedTemporaryFile(dir=run, mode="w", encoding="utf8", delete=False) as file:
        json.dump(summary, file, indent=2, ensure_ascii=False, allow_nan=False)
        file.write("\n")
    Path(file.name).replace(run / "summary.json")


def check(ok, item):
    if not ok:
        raise ValueError(f"验收缺失或不匹配 {item}")


def validate(run, summary, version, *, handoff=False):
    stages = summary.get("stages", {})
    for name in sorted(required | stages.keys()):
        check(type(stages.get(name)) is int and stages[name] == 0, name)
    if handoff:
        check(summary.get("complete") is True, "未完成")
    for field in ("pending", "sourceChanges"):
        check(summary.get(field) == [], field)
    head, changes = source()
    check(summary.get("head") == head, "head")
    check(not changes, "sourceChanges")
    check(regression(summary) == summary.get("added"), "added")
    for name in ("pilot", "onboarding", "concurrency", "recovery", "water", "limits"):
        path = run / f"{name}.json"
        check(path.is_file() and summary.get(name) and json.loads(path.read_text()) == summary[name], name)
    check(summary["pilot"]["performance"]["count"] == 120 and not summary["pilot"]["performance"]["errors"], "pilot")
    c = summary["concurrency"]
    check(len(c["facts"]) >= 13 and not c["errors"] and not c["unknown"], "concurrency")
    check(summary["recovery"]["final"]["result"] == "Matched", "recovery")
    try:
        check(summary.get("metrics") and summarize(run / "metrics.json", verify=True) == summary["metrics"], "metrics")
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise ValueError(f"metrics 证据异常 {error}") from error

    folder = run / "packages"
    evidence = json.loads((folder / "packages.json").read_text())
    check(summary.get("packages") == evidence and evidence["version"] == version, "packages 版本")
    names = (root / "eng/candidate-packages.txt").read_text().splitlines()
    expected = {f"{name}.{version}.nupkg" for name in names}
    hashes = summary.get("checksums", {})
    check(set(evidence["dependencies"]) == set(names) and set(hashes) == expected and hashes == evidence["sha256"]
          and {p.name for p in folder.iterdir()} == expected | {"packages.json", "SHA256SUMS"}
          and (folder / "SHA256SUMS").read_text().splitlines() == [f"{hashes[f]}  {f}" for f in sorted(expected)]
          and all(not p.is_symlink() for p in folder.iterdir())
          and all(digest(folder / f) == hashes[f] for f in expected), "packages 清单与 SHA-256")
    previous = json.loads(history.read_text())
    old = previous["packages"]["version"]
    clean = evidence["clean"]
    check(clean.get("Combined") == sorted(f"{n}/{version}" for n in names if n != "NexDDD.Templates"), "clean")
    if evidence["mode"] == "original":
        check(not handoff and evidence["head"] == previous["head"] and evidence["validationHead"] == head
              and hashes == previous["checksums"] and not evidence["upgrade"], "original")
    else:
        upgraded = dict(evidence["upgrade"])
        if "Upgrade" in upgraded:
            upgraded["WaterWorks"] = upgraded.pop("Upgrade")
        check(evidence["mode"] == "upgrade" and evidence["head"] == head and version != old
              and evidence["previousVersion"] == old and upgraded == clean, "upgrade")
    framework = ("NexDDD.Core", "NexDDD.Provider.EntityFrameworkCore")
    for role, target, origin in (("history", old, previous["checksums"]), ("target", version, hashes)):
        tested = summary["onboarding"].get(role, {})
        check(tested.get("isolatedLocalFeed") and tested.get("projectReferences") == 0
              and tested.get("guideSha256") == digest(root.parent / "docs/development/M8-onboarding.md")
              and tested.get("original") == {k: origin[f"{k}.{target}.nupkg"] for k in framework}
              and tested.get("loaded") == dict.fromkeys(framework, target)
              and all(tested["direct"][k] == f"[{target}]" for k in framework), "onboarding " + role)

    water = summary["water"]
    check(water["sameResponses"] == 8 and water["conflicts"] == 4 and water["revoked"] and water["crossTenantDenied"]
          and water["recovered"]["status"] == "Matched" and water["manual"]["status"] == "Manual"
          and len({(x["tenant"], x["number"]) for x in water["facts"]}) == 13, "water")
    graph = summary.get("waterDependencies", {})
    modules = (*framework, "NexDDD.Provider.Cap", "NexDDD.Provider.Cap.PostgreSql", "NexDDD.Provider.Redis")
    check(graph.get("isolated") and graph.get("version") == version and graph.get("projectReferences") == 0
          and graph["sha256"] == {n: hashes[f"{n}.{version}.nupkg"] for n in modules}
          and graph == json.loads((run / "water.dependencies.json").read_text()), "waterDependencies")

    limits = summary["limits"]
    check(limits["limits"] == dict(perKey=1, fullRejected=1, canceled=1, timedOut=1, exceptionReleased=True, idle=0),
          "limits")
    processes = limits["processes"]
    check(processes["lostExit"] == 81 and processes["replay"] == 300 and processes["unknownCalls"] == 1
          and processes["writers"] == 2 and processes["balance"] == 326 and len(processes["facts"]) == 18, "limits 进程")
    try:
        check(compare(run / "comparison.jsonl", verify=True) == summary.get("comparison"), "comparison")
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise ValueError(f"comparison 证据异常 {error}") from error
