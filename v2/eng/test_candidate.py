"""检查候选交接不会覆盖已有版本，包括内容不同、部分缺失和额外文件。"""
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
import json
from test_handoff import HandoffTests
from verify_metrics import check_contention, percentiles, queue_profile, spread, summarize, verify_wave
from verify_cluster import check_cost, cluster, expected, profile, soak
from verify_dispatch import compare as compare_dispatch, read as read_dispatch
from regression import regression, check_docs, version

from candidate_evidence import stage, archived, history, local_preview, digest
from verify_stability import capacity, broker, rolling
from unittest.mock import patch


# <summary>核对候选包归档、文档链接与分组回归，防止同版覆盖和漏跑用例。</summary>
class CandidateTests(unittest.TestCase):
    # <summary>旧版演练包逐项验摘要，缺包、变更内容或其他版本都不能进入缓存。</summary>
    def test_local_preview_checks_the_retained_packages(self):
        with TemporaryDirectory() as folder:
            directory = Path(folder)
            package = directory / "NexDDD.Core.2.0.0-alpha.3.nupkg"
            package.write_bytes(b"test")
            hashes = {package.name: digest(package)}
            metadata = directory / "packages.json"
            metadata.write_text(json.dumps(dict(version="2.0.0-alpha.3", sha256=hashes)))
            self.assertEqual(hashes, local_preview(directory, ["NexDDD.Core"])[2])
            with self.assertRaises(ValueError):
                local_preview(directory, ["NexDDD.Core", "NexDDD.Web"])
            package.write_bytes(b"changed")
            with self.assertRaises(ValueError):
                local_preview(directory, ["NexDDD.Core"])
            metadata.write_text(json.dumps(dict(version="2.0.0-alpha.2", sha256=hashes)))
            with self.assertRaises(ValueError):
                local_preview(directory, ["NexDDD.Core"])

    # <summary>核对限流不增加成功吞吐，缺档、超预算、被拒却已开连接以及未决均要拦截。</summary>
    def test_burst_capacity(self):
        rows, balances = [], {}
        host = dict(cores=2, elapsedMs=100, cpuMs=10, allocated=100000, rss=2000, gc=[0, 0, 0],
                    threads=4, threadQueue=0, poolObserved=True, busyConnections=4, poolPending=0)
        for shape in ("spread", "hot"):
            for width in (12, 32, 64, 128, 256, 512):
                for turn in range(1, 2 if width == 12 else 4):
                    samples = []
                    for index in range(width):
                        key = 101 if shape == "hot" else 102 + index % 32
                        if index < 76:
                            balances[key] = balances.get(key, 200) + 1
                            samples.append(dict(Account=key, Balance=balances[key], Returned=50, End=80,
                                                Commands=5, Opens=2, Rollbacks=0))
                        else:
                            samples.append(dict(Account=key, Balance=None, Returned=1, End=None,
                                                Commands=0, Opens=0, Rollbacks=0))
                    rows.append(dict(shape=shape, width=width, round=turn, host=host, gcPauseMs=0, samples=samples))
        rows.append(dict(completed=True, count=1968, errors=0, unknown=0))
        last = capacity(rows)["profiles"][-1]
        self.assertEqual((228, 1308, 1520, 950), tuple(last[k] for k in
                         ("accepted", "rejected", "paymentsPerSec", "verifiedPerSec")))
        for change in (dict(host=dict(host, allocated=200_000_000)), dict(host=dict(host, poolObserved=False)),
                       dict(round=2), dict(samples=rows[-2]["samples"][:-1])):
            with self.assertRaises(ValueError):
                capacity([*rows[:-2], {**rows[-2], **change}, rows[-1]])
        rows[-2]["samples"][-1]["Opens"] = 1
        with self.assertRaises(ValueError):
            capacity(rows)
        with self.assertRaises(ValueError):
            capacity(rows[1:])

    # <summary>积压必须确实发生并清空，两个原始进程都需轮换，切换后不允许再次提交。</summary>
    def test_interruption_and_rollout(self):
        offline = dict(offline=True, backlog=[8, 16, 16], limit=16, paused=8, offlineMs=7000, retried=16)
        after = dict(completed=True, count=25, published=25, recoveryMs=100, pending=0, errors=0, unknown=0)
        broker([offline, after])
        for change in (dict(pending=1), dict(recoveryMs=60001), dict(published=26), dict(unknown=1)):
            with self.assertRaises(ValueError):
                broker([offline, {**after, **change}])
        for change in (dict(backlog=[0, 0, 0]), dict(offlineMs=999), dict(retried=15)):
            with self.assertRaises(ValueError):
                broker([{**offline, **change}, after])
        first = dict(stopped=1, survivor=2, started=3, written=8, replayed=8, replayCommits=0)
        second = dict(first, stopped=2, survivor=3, started=4)
        fault = dict(failover=True, winnerCount=1, changed="Conflict", interrupted=4, replayed=3, balance=201)
        end = dict(completed=True, count=20, errors=0, unknown=0)
        rolling([first, second, fault, end])
        for change in (dict(survivor=1), dict(started=1), dict(replayCommits=1), dict(written=0)):
            with self.assertRaises(ValueError):
                rolling([first, {**second, **change}, fault, end])
        with self.assertRaises(ValueError):
            rolling([first, second, dict(fault, winnerCount=2), end])

    # <summary>核对正式矩阵档数，防止冒烟样本或单个进程冒充跨实例竞争。</summary>
    def test_cluster_guards(self):
        self.assertEqual(146, len(set(expected(False))))
        self.assertEqual(9, len(set(expected(True))))
        with self.assertRaises(ValueError):
            cluster([{}, {}, dict(completed=True, smoke=True)])
        with self.assertRaises(ValueError):
            profile(dict(nodes=2, mode="full", shape="compete", width=8, pids=[1, 1]), set())
        check_cost(dict(Rollbacks=0, Opens=2, Commands=5))
        check_cost(dict(Rollbacks=2, Opens=8, Commands=13))
        with self.assertRaises(ValueError):
            check_cost(dict(Rollbacks=2, Opens=8, Commands=14))
        for opens, commands in ((3, 5), (3, 6), (2, 6), (2, 7), (0, 0)):
            with self.assertRaises(ValueError):
                check_cost(dict(Rollbacks=0, Opens=opens, Commands=commands))

    # <summary>长测必须有连续三十个完整窗口，核对笔数、分段顺序和未决结果。</summary>
    def test_soak_guards(self):
        trace = dict(batchOffsetMs=1, paymentMs=10, deviceWaitMs=3, deviceCheckMs=2, reportWaitMs=0, reportCheckMs=3,
                     queueSamples=1, commands=6, rollbacks=0, threads=8, pending=0, gcPauseMs=0,
                     queueMs=5, transactionMs=4, commandMs=3, openMs=1)
        rows = [dict(minute=i, seconds=60*i, batches=60, count=600*i, batchP95=10, maxMs=20,
                     slowest=dict(trace, batchSeconds=60*i-5),
                     errors=0, unknown=0, rss=100, managed=20, retries=0, gc=[1, 0, 0],
                     cpuMs=i*100, allocated=i*6000, pending=0, threads=8) for i in range(1, 122)]
        self.assertEqual(10, soak([*rows[:120], dict(completed=True, minutes=120, count=72000)])["bytesPerOp"])
        with self.assertRaises(ValueError):
            soak([*rows, dict(completed=True, minutes=121, count=72600)])
        rows = rows[:30]
        end = dict(completed=True, minutes=30, count=18000)
        self.assertEqual(18000, soak([*rows, end])["count"])
        with self.assertRaises(ValueError):
            soak([*rows, end], 120)
        with self.assertRaises(ValueError):
            soak([*rows[:-5], *(dict(r, rss=201) for r in rows[-5:]), end])
        for broken in (rows, [*rows[:-1], end], [*rows, dict(end, count=1)]):
            with self.assertRaises(ValueError):
                soak(broken)
        for change in (dict(unknown=1), dict(errors=1), dict(seconds=5), dict(count=10), dict(minute=2),
                       dict(gc=[2, 1, 1]), dict(pending=-1), dict(cpuMs=float("inf")), dict(allocated=90000)):
            with self.assertRaises(ValueError):
                soak([{**rows[0], **change}, *rows[1:], end])
        rows[14]["maxMs"] = 500
        summary = soak([*rows, end])
        self.assertEqual(15, summary["worstMinute"])
        self.assertEqual(rows[14]["slowest"], summary["slowest"])
        for change in (dict(queueSamples=0), dict(commands=0), dict(queueMs=13), dict(batchSeconds=60),
                       dict(gcPauseMs=-1), dict(threads=0), dict(paymentMs=float("nan")), dict(deviceWaitMs=10),
                       dict(account=1), dict(pending=1.5)):
            with self.assertRaises(ValueError):
                soak([dict(rows[0], slowest={**rows[0]["slowest"], **change}), *rows[1:], end])
        with self.assertRaises(ValueError):
            soak([dict(rows[0], slowest=None), *rows[1:], end])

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

    # <summary>各阶段按单笔计算后再取分位数，不能直接用两列的分位数相减。</summary>
    def test_queue_profile_uses_matching_samples(self):
        first = dict(permit=9, queue=8, commit=13, returned=14, queueSamples=1, transaction=3, commands=2)
        second = dict(first, permit=4, queue=1, returned=17)
        result = queue_profile([first, second])
        self.assertEqual(3, result["beforeQueue"]["p99"])
        self.assertEqual(13, result["afterQueue"]["p99"])
        for change in (dict(permit=14), dict(queue=11), dict(queueSamples=0), dict(queueSamples=2),
                       dict(queue=-1), dict(transaction=8), dict(commands=float("nan")), dict(permit=None)):
            with self.assertRaises(ValueError):
                queue_profile([first, {**first, **change}])

    # <summary>生成一批可核对同时请求数的分散账户计时，包含排队后的实际许可持有区间。</summary>
    @staticmethod
    def spread_wave(cycle, offset):
        limit = (0, 12, 16, 24)[(cycle + offset) % 4]
        samples = []
        for index in range(32):
            admitted = 10 * (index // (limit or 32))
            samples.append(dict(number=f"spread-{cycle}-{limit}-{index}", account=102 + index,
                                scheduled=0, admitted=admitted, permit=admitted + 2, queue=1,
                                commit=admitted + 6, posted=admitted + 8, returned=admitted + 9,
                                transaction=4, commands=3, outsideMs=1, commitMs=1, openMs=1, flushMs=1,
                                commandCount=5, opens=2, queueSamples=1, flushSamples=1, retries=0,
                                device=32, report=34, receipt=36, end=40))
        return dict(round=cycle, offset=offset, limit=limit, samples=samples, retries=0, gcPauseMs=1,
                    resources=dict(elapsedMs=45, cpuMs=12, rss=100, threads=8, allocated=512, threadQueue=0))

    # <summary>首批不计入稳态，入口等待计入入账，重复账户、并发超限、错误时序及未知结果都必须被拦截。</summary>
    def test_spread_evidence(self):
        rows = [self.spread_wave(i, j) for i in range(49) for j in range(4)]
        end = dict(completed=True, parallelSend=True, count=6272, rounds=48, retries=0, errors=0, unknown=0)
        result = spread([*rows, end])
        self.assertTrue(result["parallelSend"])
        self.assertEqual([1536] * 4, [r["count"] for r in result["profiles"]])
        self.assertEqual(20, result["profiles"][1]["ms"]["admission"]["p99"])
        self.assertEqual(29, result["profiles"][1]["ms"]["returned"]["p99"])
        for invalid in (rows, [*rows, dict(end, unknown=1)], [*rows, dict(end, count=6144)],
                        [*rows, dict(end, parallelSend=None)], [rows[1], rows[0], *rows[2:], end]):
            with self.assertRaises(ValueError):
                spread(invalid)
        limited = rows[1]
        for change in (dict(admitted=0), dict(account=102), dict(permit=99), dict(commandCount=6),
                       dict(flushSamples=0), dict(flushMs=10), dict(openMs=-1), dict(posted=42), dict(retries=1)):
            samples = list(limited["samples"])
            samples[12] = dict(samples[12], **change)
            with self.assertRaises(ValueError):
                verify_wave(dict(limited, samples=samples))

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
