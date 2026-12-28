"""分组核对已验收用例及现行接入入口，不依赖历史包是否已下载。"""
import json
from pathlib import Path
import re

from candidate_evidence import fixtures
from candidate_version import version

root = Path(__file__).resolve().parents[1]
baseline = fixtures / "M9-results.json"
groups = ("base", "postgres", "sqlserver", "mysql", "redis", "cap")


def regression(summary, *, sql_pending=False):
    previous = json.loads(baseline.read_bytes())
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


# <summary>核对首页架构图、两份文档的候选信息、本地链接和章节锚点，发现偏差时抛出异常。</summary>
# <param name="home">测试时传入的首页内容，省略时读取仓库首页。</param>
# <param name="guide">测试时传入的使用说明内容，省略时读取当前教程。</param>
def check_docs(home=None, guide=None):
    readme = root.parent / "README.md"
    manual = root.parent / "docs/使用说明.md"
    home = readme.read_text(encoding="utf-8") if home is None else home
    guide = manual.read_text(encoding="utf-8") if guide is None else guide
    count = len((root / "eng/candidate-packages.txt").read_text().splitlines())
    if not re.search(r"^```mermaid\nflowchart .+?^```$", home, re.M | re.S):
        raise ValueError("首页缺少整体架构图")
    pages = {readme: home, manual: guide}
    for path, text in pages.items():
        if re.findall(r"预览版 `([^`]+)`", text) != [version]:
            raise ValueError(f"{path.name} 当前版本应为 {version}")
        if re.findall(r"\[(\d+) 个包\]", text) != [str(count)]:
            raise ValueError(f"{path.name} 当前包数应为 {count}")
        links = re.findall(r"\]\(([^)]+)\)", text)
        if not links:
            raise ValueError(f"{path.name} 缺少接入链接")
        for link in links:
            if link.startswith("https://"):
                continue
            name, _, anchor = link.partition("#")
            target = (path.parent / name).resolve() if name else path
            if not target.exists():
                raise ValueError(f"{path.name} 无效链接 {link}")
            if anchor and target in pages and pages[target].count(f'<a name="{anchor}"></a>') != 1:
                raise ValueError(f"{path.name} 无效章节 {link}")
    if "](docs/使用说明.md" not in home:
        raise ValueError("首页缺少使用说明入口")
    for marker in ("NexDDD.Samples.Blog.Api", "nexddd-api", "AddNexDDDWeb"):
        if marker not in home or marker not in guide:
            raise ValueError(f"首页或使用说明缺少博客入口 {marker}")
    for tier in ("fast", "integration", "release"):
        if f"bash v2/eng/verify.sh {tier}" not in guide:
            raise ValueError(f"使用说明缺少验证入口 {tier}")


if __name__ == "__main__":
    check_docs()
    print("架构图、当前版本、包数、文档链接及章节核对通过。")
