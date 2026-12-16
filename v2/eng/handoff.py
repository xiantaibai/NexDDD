"""仅将已通过完整验收且来源可追溯的包集移交到本机版本目录。"""
import json
from pathlib import Path
import sys

from candidate_evidence import digest, stage
from candidate_version import version


def handoff(run):
    root = Path(__file__).resolve().parents[1]
    summary = json.loads((run / "summary.json").read_text())
    packages = run / "packages"
    evidence = json.loads((packages / "packages.json").read_text())
    if evidence.get("mode") != "upgrade":
        raise ValueError("原包复验或临时构建不产生新候选，禁止交接。")
    names = (root / "eng/candidate-packages.txt").read_text().splitlines()
    expected = {f"{name}.{version}.nupkg" for name in names}
    required = {"matrix", "base", "postgres", "sqlserver", "mysql", "redis", "cap", "packages", "handoffGuard", "pilot", "migration"}
    if (summary["pending"] or summary["sourceChanges"] or not required <= summary["stages"].keys()
            or any(summary["stages"].values()) or summary["head"] != evidence["head"]
            or summary["packages"] != evidence or evidence["version"] != version):
        raise ValueError("验收不完整或源码版本不一致")
    if (expected != set(summary["checksums"]) or summary["checksums"] != evidence["sha256"]
            or {p.name for p in packages.iterdir()} != expected | {"packages.json", "SHA256SUMS"}
            or (packages / "SHA256SUMS").read_text().splitlines() != [
                f"{summary['checksums'][file]}  {file}" for file in sorted(expected)]
            or any(digest(packages / file) != summary["checksums"][file] for file in expected)):
        raise ValueError("候选包内容不匹配")
    stage(packages, root / "artifacts/candidate" / version)


if __name__ == "__main__":
    handoff(Path(sys.argv[1]))
