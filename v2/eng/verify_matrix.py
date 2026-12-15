"""核对设计、任务和历史验收证据的引用。索引完整性不代表某一数据库已经通过验收。"""
import csv
from pathlib import Path
import re


folder = Path(__file__).resolve().parents[2] / "docs/nexddd-2.0/docs"


def rows(prefix, width):
    file, = folder.glob(prefix + "-*.csv")
    with file.open(encoding="utf-8-sig", newline="") as stream:
        data = list(csv.reader(stream))
    if any(len(row) != width for row in data):
        raise SystemExit(f"{file.name} 存在列数异常")
    return data[1:]


def check(condition, message):
    if not condition:
        raise SystemExit(message)


def decisions_for(value):
    numbers = set()
    for group in value.split(","):
        bounds = [int(part) for part in group.split("-")]
        numbers.update(range(bounds[0], bounds[-1] + 1))
    return numbers


tasks = rows("M1-M5", 9)
decisions = rows("Q1-Q133", 7)
cases = rows("T01-T14", 10)
expected_tasks = [f"M{phase}-{i:02d}" for phase, count in enumerate((6, 5, 4, 3, 3), 1)
                  for i in range(1, count + 1)]
check([row[0] for row in tasks] == expected_tasks, "任务编号不完整或重复")
check([row[0] for row in decisions] == [f"Q{i}" for i in range(1, 134)], "决策编号不完整或重复")
for number, row in enumerate(decisions, 1):
    adr = folder / "adr" / row[3]
    check(adr.is_file() and re.search(rf"\bQ{number}\b", adr.read_text()), f"{row[0]} 缺少决策原文")
    owners = [task[0] for task in tasks if number in decisions_for(task[3])]
    check(owners == [row[4]], f"{row[0]} 与任务主责范围不一致")
for task in tasks:
    check(task[8] and (folder / task[8]).is_file(), f"{task[0]} 缺少记录路径")
expected = {f"T{i:02d}" for i in range(1, 15)}
original = {row[0]: row[:5] for row in cases if not row[5] and row[8] == "未运行"}
check(original.keys() == expected, "原始用例不完整")
coverage = set()
for row in cases:
    code = row[0]
    check(row[:5] == original.get(code) and row[2] in expected_tasks, f"{code} 用例定义存在差异")
    if not row[5]:
        continue
    check(row[7] and row[8] and (folder / row[9]).is_file(), f"{code} 缺少实测摘要或证据路径")
    check(re.fullmatch(r"[0-9a-f]{7,40}", row[6]), f"{code} 缺少提交号")
    if code in {"T04", "T07", "T09", "T10", "T11", "T12"} and "CAP" not in row[5]:
        continue
    if row[8] in {"通过", "本地通过", "真实断线通过", "显式重试通过", "故障注入通过"}:
        coverage.add(code)
check(coverage == expected, f"缺少适用组合的通过记录 {sorted(expected - coverage)}")
print("已核对 133 项决策与 21 项任务的主责关系、14 份用例定义和实测证据路径。")
