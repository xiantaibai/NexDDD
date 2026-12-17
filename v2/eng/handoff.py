"""仅将已通过完整验收且来源可追溯的包集移交到本机版本目录。"""
import json
from pathlib import Path
import sys

from candidate_evidence import stage
from acceptance import validate
from candidate_version import version


def handoff(run):
    root = Path(__file__).resolve().parents[1]
    summary = json.loads((run / "summary.json").read_text())
    packages = run / "packages"
    evidence = json.loads((packages / "packages.json").read_text())
    if evidence.get("mode") != "upgrade":
        raise ValueError("原包复验或临时构建不产生新候选，禁止交接。")
    validate(run, summary, version, handoff=True)
    stage(packages, root / "artifacts/candidate" / version)


if __name__ == "__main__":
    handoff(Path(sys.argv[1]))
