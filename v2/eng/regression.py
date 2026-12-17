"""分组核对已验收用例及现行接入入口，不依赖历史包是否已下载。"""
import json
from pathlib import Path
import re

from candidate_version import version

root = Path(__file__).resolve().parents[1]
baseline = root.parent / "docs/development/M9-results.json"
groups = ("base", "postgres", "sqlserver", "mysql", "redis", "cap")


def regression(summary, *, sql_pending=False):
    previous = json.loads(baseline.read_text())
    failures = []
    for group in groups:
        if group == "sqlserver" and sql_pending and group not in summary:
            continue
        actual = summary.get(group, {})
        for name, status in previous[group].items():
            if actual.get(name) != status:
                failures.append(f"{group} {name} 期待 {status}，实际 {actual.get(name, '缺失')}")
        for name, status in actual.items():
            if status != "Passed" and not (group == "base" and status == "NotExecuted"):
                failures.append(f"{group} {name} 状态 {status}")
    if failures:
        raise ValueError("\n".join(failures))
    return sorted(set(summary["base"]) - set(previous["base"]))


def check_docs(home=None, guide=None):
    readme = root.parent / "README.md"
    candidate = root.parent / "docs/development/candidate.md"
    home = readme.read_text() if home is None else home
    guide = candidate.read_text() if guide is None else guide
    count = len((root / "eng/candidate-packages.txt").read_text().splitlines())
    for path, text in ((readme, home), (candidate, guide)):
        current = text.split("## 历史", 1)[0]
        if re.findall(r"当前候选版本 `([^`]+)`", current) != [version]:
            raise ValueError(f"{path.name} 当前版本应为 {version}")
        if re.findall(r"本地候选包 (\d+) 个", current) != [str(count)]:
            raise ValueError(f"{path.name} 当前包数应为 {count}")
        links = re.findall(r"\]\(([^)#]+)", current)
        if not links:
            raise ValueError(f"{path.name} 缺少接入链接")
        for link in links:
            if not link.startswith("https://") and not (path.parent / link).exists():
                raise ValueError(f"{path.name} 无效链接 {link}")


if __name__ == "__main__":
    check_docs()
    print("当前版本、包数及指引链接核对通过。")
