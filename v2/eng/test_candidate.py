"""检查候选交接不会覆盖已有版本，包括内容不同、部分缺失和额外文件。"""
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
import json
from test_handoff import HandoffTests
from verify_metrics import check_contention, percentiles, summarize
from verify_dispatch import compare as compare_dispatch, read as read_dispatch
from regression import regression, check_docs, version

from candidate_evidence import stage, archived, history
from unittest.mock import patch


# <summary>核对候选包归档、文档链接与分组回归，防止同版覆盖和漏跑用例。</summary>
class CandidateTests(unittest.TestCase):
    # <summary>校验交易计量的上界，不能用空计数掩盖回滚或数据库访问回归。</summary>
    def test_contention_guard(self):
        profile = dict(hot=True, concurrency=32, count=1002, rollbackConflicts=0,
                       sql=dict(transaction=7014, framework=9018))
        check_contention(dict(profiles=[profile]))
        for change in (dict(rollbackConflicts=1), dict(sql={}),
                       dict(sql=dict(transaction=7015, framework=9018)),
                       dict(sql=dict(transaction=6012, framework=9019))):
            with self.assertRaises(ValueError):
                check_contention(dict(profiles=[profile, {**profile, **change}]))

    # <summary>缺轮、重复轮次、分配超标和同机吞吐下降时不得将分发基准标记为通过。</summary>
    def test_dispatch_regression_guards(self):
        metrics = {"core/Nex-shared-command": {"ops_s": 1_000_000, "cpu_us": 1, "bytes_op": 184}}
        compare_dispatch(metrics, metrics)
        for field, value in (("ops_s", 800_000), ("bytes_op", 224), ("cpu_us", 1.5)):
            sample = {"core/Nex-shared-command": {**metrics["core/Nex-shared-command"], field: value}}
            with self.assertRaises(ValueError):
                compare_dispatch(sample, metrics)
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "events.csv"
            row = "1,Nex-0,100,1,100,10,0\n"
            for repeated in (1, 2):
                path.write_text("round,case,count,seconds,ops_s,cpu_ns,bytes_op\n" + row * repeated)
                with self.assertRaises(ValueError):
                    read_dispatch(path, "events")

    # <summary>入口或模板示例缺失时中止验证，防止仓库首页与使用说明指向不同业务。</summary>
    def test_beginner_path_and_validation_tiers(self):
        home = (self.root / "README.md").read_text(encoding="utf-8")
        guide = (self.root / "docs/使用说明.md").read_text(encoding="utf-8")
        for key in ["NexDDD.Samples.Blog.Api", "nexddd-api", "AddNexDDDWeb"]:
            with self.assertRaises(ValueError):
                check_docs(home=home.replace(key, "Removed"))
        for tier in ["fast", "integration", "release"]:
            with self.assertRaises(ValueError):
                check_docs(guide=guide.replace("verify.sh " + tier, "Removed"))

    def setUp(self):
        self.root = Path(__file__).resolve().parents[2]
        self.results = json.loads(history.read_bytes())

    def test_remove_upgrade_from_all_groups(self):
        name = next(n for n in self.results["base"] if "UpgradeAndRollbackPopulatedExecutions" in n)
        for group in ("base", "postgres", "mysql", "sqlserver"):
            del self.results[group][name]
        with self.assertRaisesRegex(ValueError, "base.*UpgradeAndRollbackPopulatedExecutions"):
            regression(self.results)

    def test_remove_snowflake(self):
        name = next(n for n in self.results["base"] if ".Snowflake.Tests." in n)
        del self.results["base"][name]
        with self.assertRaisesRegex(ValueError, "base.*" + name):
            regression(self.results)

    def test_applicable_skip_and_changed_status(self):
        name = next(n for n in self.results["postgres"] if "UpgradeAndRollback" in n)
        self.results["postgres"][name] = "NotExecuted"
        with self.assertRaisesRegex(ValueError, "postgres.*" + name):
            regression(self.results)
        self.results["postgres"][name] = "Passed"
        self.results["base"][name] = "Passed"
        with self.assertRaisesRegex(ValueError, "base.*" + name):
            regression(self.results)

    def test_missing_group(self):
        del self.results["redis"]
        with self.assertRaisesRegex(ValueError, "redis"):
            regression(self.results)

    def test_baseline_and_new(self):
        self.assertEqual([], regression(self.results))
        self.results["base"]["New.Feature"] = "Passed"
        self.assertEqual(["New.Feature"], regression(self.results))

    # <summary>两份入口都要匹配实际版本和包数，同时核对架构图、文件链接及跨页锚点。</summary>
    def test_current_guides(self):
        check_docs()
        home = (self.root / "README.md").read_text(encoding="utf-8")
        guide = (self.root / "docs/使用说明.md").read_text(encoding="utf-8")
        for key, page in (("home", home), ("guide", guide)):
            with self.subTest(page=key):
                with self.assertRaisesRegex(ValueError, "版本"):
                    check_docs(**{key: page.replace(version, "outdated")})
                with self.assertRaisesRegex(ValueError, "包数"):
                    check_docs(**{key: page.replace(" 个包]", "0 个包]")})
        with self.assertRaisesRegex(ValueError, "架构图"):
            check_docs(home.replace("mermaid", "text"))
        with self.assertRaisesRegex(ValueError, "无效链接"):
            check_docs(home.replace("docs/使用说明.md", "missing.md"))
        with self.assertRaisesRegex(ValueError, "无效章节"):
            check_docs(home.replace("#quickstart", "#missing"))
        with self.assertRaisesRegex(ValueError, "无效章节"):
            check_docs(guide=guide.replace("#samples", "#missing"))

    def test_missing_original_packages(self):
        with TemporaryDirectory() as empty, patch.dict("os.environ", NEXDDD_HISTORY_FEED=empty):
            with self.assertRaisesRegex(ValueError, "clean-only"):
                archived(self.root / "v2")

    def test_metrics_require_all_rounds(self):
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "metrics.json"
            path.write_text("[]")
            with self.assertRaisesRegex(ValueError, "六档"):
                summarize(path)
            path.write_text(json.dumps([dict(hot=hot, width=w, round=n, samples=[])
                                       for hot in (False, True) for w in (1, 8, 32) for n in (1, 2, 3)]))
            with self.assertRaisesRegex(ValueError, "样本不足"):
                summarize(path)

    def test_nearest_rank(self):
        self.assertEqual(percentiles(range(100, 0, -1)), {"p50": 50, "p95": 95, "p99": 99})
        with self.assertRaisesRegex(ValueError, "计时无效"):
            percentiles([1, float("nan")])

    def test_immutable_handoff(self):
        with TemporaryDirectory() as tmp:
            source = Path(tmp) / "build"
            source.mkdir()
            package = source / "Sample.1.0.0.nupkg"
            package.write_bytes(b"first")
            target = Path(tmp) / "handoff/1.0.0"
            stage(source, target)
            stage(source, target)
            package.write_bytes(b"second")
            with self.assertRaises(FileExistsError):
                stage(source, target)
            self.assertEqual((target / package.name).read_bytes(), b"first")
            package.write_bytes(b"first")
            (source / "Another.1.0.0.nupkg").write_bytes(b"extra")
            with self.assertRaises(FileExistsError):
                stage(source, target)
            self.assertEqual(list(target.iterdir()), [target / package.name])


if __name__ == "__main__":
    unittest.main()
