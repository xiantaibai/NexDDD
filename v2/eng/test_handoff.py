"""在临时目录中直接调用交接入口，所有包均为合成占位，禁止复制到候选目录。"""
from copy import deepcopy
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from candidate_evidence import digest, fixtures
from handoff import handoff
from verify_metrics import summarize


def synthetic_comparison(path):
    from compare_water import cases, compare
    with path.open("w") as file:
        for index, (shape, width) in enumerate(cases):
            for n in range(4):
                size = max(width, 10) if not n else 334
                samples = []
                for i in range(size):
                    account = 701 if shape == "hot" or shape == "mixed" and i % 2 == 0 else 702 + (i//2 if shape == "mixed" else i) % 32
                    request = dict(Account=account, Amount=1, Payment=f"{shape}-{width:02}-{n}-{i:04}", Fingerprint="test")
                    samples.append(dict(Request=request, Status="success", Receipt=201, Rollbacks=0, VersionRetries=0,
                                        Queue=0, Transaction=1, Commit=1, Returned=2, Device=3, Report=3, Ack=4,
                                        SimulatedWrite=1, Verify=1, End=5))
                for mode in ("AB" if (n+index)%2 == 0 else "BA"):
                    file.write(json.dumps(dict(shape=shape, width=width, count=size, strategy=mode, round=n, valid=True,
                                             allocated=100, elapsed=100, sql=100, checkSql=1, batchVerifyMs=1,
                                             samples=samples)) + "\n")
    return compare(path)


# <summary>以合成升级包验证真实交接入口的完成条件，在复制前拦截并检查每个反例。</summary>
class HandoffTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        run = cls.run_dir = Path(cls.tmp.name)
        root = Path(__file__).resolve().parents[1]
        source = json.loads((fixtures / "M8-results.json").read_bytes())
        cls.version = "2.0.0-test.9"
        head = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True, cwd=root).strip()
        folder = run / "packages"
        folder.mkdir()
        hashes = {}
        for name in (root / "eng/candidate-packages.txt").read_text().splitlines():
            file = folder / f"{name}.{cls.version}.nupkg"
            file.write_text(name)
            hashes[file.name] = digest(file)
        (folder / "SHA256SUMS").write_text("".join(f"{hashes[n]}  {n}\n" for n in sorted(hashes)))
        graph = {"Combined": sorted(f"{n}/{cls.version}" for n in source["packages"]["dependencies"] if n != "NexDDD.Templates")}
        packages = dict(mode="upgrade", version=cls.version, previousVersion="2.0.0-alpha.2", head=head,
                        sha256=hashes, clean=graph, upgrade=graph, dependencies=source["packages"]["dependencies"])
        (folder / "packages.json").write_text(json.dumps(packages))
        source.update(head=head, packages=packages, checksums=hashes, complete=True)
        history = source["onboarding"]
        history["loaded"] = {name: "2.0.0-alpha.2" for name in history["original"]}
        target = deepcopy(history)
        for name in target["original"]:
            target["original"][name] = hashes[f"{name}.{cls.version}.nupkg"]
            target["loaded"][name] = cls.version
            target["direct"][name] = f"[{cls.version}]"
        source["onboarding"] = dict(history=history, target=target)
        # 合成交接测试的完整样本，不修改历史记录。下方逐项删除新阶段以核对拒绝条件。
        source["stages"].update({f"template-{engine}": 0 for engine in ("postgres", "sqlserver", "mysql")})
        source["stages"].update(water=0, limits=0, comparison=0, registry=0, unique=0)
        original = json.loads((fixtures / "M9-results.json").read_bytes())
        source["limits"] = original["limits"]
        source["water"] = original["water"]
        (run / "limits.json").write_text(json.dumps(source["limits"]))
        source["comparison"] = synthetic_comparison(run / "comparison.jsonl")
        source["waterDependencies"] = dict(isolated=True, version=cls.version, projectReferences=0,
            sha256={n: hashes[f"{n}.{cls.version}.nupkg"] for n in ("NexDDD.Core", "NexDDD.Provider.Cap",
                "NexDDD.Provider.Cap.PostgreSql", "NexDDD.Provider.Redis", "NexDDD.Provider.EntityFrameworkCore")})
        (run / "water.dependencies.json").write_text(json.dumps(source["waterDependencies"]))
        (run / "unique.dependencies.json").write_text(json.dumps(source["waterDependencies"]))
        fact = dict(tenant=11, number="legacy", Account=701, Amount=100, receipt=300, current=300,
                    instruction="cmd", ackInstruction="cmd", MessageId="msg", reportMessage="msg", report=1, ack=1)
        source["unique"] = dict(constraint="payment_unique", state="23505", Unique=1, reads=1, outcome="RolledBack",
                                unrelatedRejected=True, withoutRollbackRejected=True, facts=[fact])
        app = dict(cases=["create-detail", "duplicate-number", "tenant-reuse", "merchant-detail", "one-writer",
                          "conditional-update", "revoked-after-read", "named-page", "named-slice", "named-export",
                          "named-counts", "cancel-stream"], costs=dict(application=dict(lines=1)), sha256={},
                   sql=dict(page=["count", "page"], slice=["slice"], export=["export"], summary=["group"]))
        source["registry"] = dict(Native=app, Nex=dict(app, sha256=target["original"]))
        for key in ("pilot", "onboarding", "concurrency", "recovery", "water", "registry", "unique"):
            (run / f"{key}.json").write_text(json.dumps(source[key]))
        raw = []
        for hot in (False, True):
            for width in (1, 8, 32):
                for i in range(1, 4):
                    rows = [dict(number=f"{hot}-{width}-{i}-{n}", account=1 if hot else n % 32, retries=0,
                                 commit=1, returned=2, device=3, report=3, receipt=4, meterWrite=1, verify=1, end=5)
                            for n in range(334)]
                    raw.append(dict(hot=hot, width=width, round=i, warmup=32, samples=rows, elapsedMs=1000,
                                    sql=dict(verification=1002, meter=334), allocated=1000, deliveryRetries=0,
                                    errors=0, unknown=0, noticeMs=1))
        (run / "metrics.json").write_text(json.dumps(raw))
        source["metrics"] = summarize(run / "metrics.json")
        cls.good = source

    def attempt(self, summary, error=None):
        (self.run_dir / "summary.json").write_text(json.dumps(summary))
        with patch("handoff.version", self.version), patch("acceptance.source", return_value=(self.good["head"], [])), patch("handoff.stage") as copy:
            if error:
                with self.assertRaisesRegex(ValueError, error):
                    handoff(self.run_dir)
                copy.assert_not_called()
            else:
                handoff(self.run_dir)
                copy.assert_called_once()

    def test_upgrade(self):
        self.attempt(self.good)

    def test_absent_stage(self):
        for key in ("onboarding", "concurrency", "recovery", "metrics", "water", "limits", "comparison",
                    "registry", "unique", "template-postgres", "template-sqlserver", "template-mysql"):
            with self.subTest(key=key):
                data = deepcopy(self.good)
                data["stages"].pop(key, None)
                self.attempt(data, key)

    def test_interrupted(self):
        data = deepcopy(self.good)
        data["complete"] = False
        self.attempt(data, "未完成")
        del data["stages"]["metrics"]
        del data["metrics"]
        self.attempt(data, "metrics")

    def test_missing_summary_and_round(self):
        data = deepcopy(self.good)
        del data["metrics"]
        self.attempt(data, "metrics")
        data = deepcopy(self.good)
        data["metrics"]["profiles"][1]["rounds"].pop()
        self.attempt(data, "metrics")

    def test_failure_or_pending(self):
        for key, change in (("pending", ["未验"]), ("sourceChanges", ["changed"]), ("head", "other")):
            with self.subTest(key=key):
                self.attempt(dict(self.good, **{key: change}), key)
        for code in (1, False, None):
            data = deepcopy(self.good)
            data["stages"]["migration"] = code
            self.attempt(data, "migration")

    def test_modes(self):
        path = self.run_dir / "packages/packages.json"
        previous = path.read_bytes()
        try:
            for mode in ("original", "temporary"):
                path.write_text(json.dumps(dict(self.good["packages"], mode=mode)))
                self.attempt(self.good, "禁止交接")
        finally:
            path.write_bytes(previous)

    def test_target_version_and_source(self):
        from verify_onboarding import target_packages, checked_package
        with self.assertRaisesRegex(SystemExit, "版本"):
            target_packages(self.run_dir / "packages")
        with TemporaryDirectory() as tmp:
            path = Path(tmp)
            (path / ".nupkg.metadata").write_text(json.dumps({"source": tmp}))
            with self.assertRaisesRegex(SystemExit, "来源"):
                checked_package(path, self.run_dir, "digest")
            (path / "test.nupkg").write_text("wrong")
            with self.assertRaisesRegex(SystemExit, "摘要"):
                checked_package(path, path, "digest")

    def test_target_does_not_fall_back_to_history(self):
        data = deepcopy(self.good)
        data["onboarding"]["target"] = data["onboarding"]["history"]
        path = self.run_dir / "onboarding.json"
        previous = path.read_bytes()
        try:
            path.write_text(json.dumps(data["onboarding"]))
            self.attempt(data, "onboarding target")
        finally:
            path.write_bytes(previous)

    def test_stale_or_damaged_evidence(self):
        for key in ("onboarding", "concurrency", "recovery"):
            self.attempt(dict(self.good, **{key: {}}), key)
        path = self.run_dir / "metrics.json.gz"
        before = path.read_bytes()
        try:
            path.write_bytes(b"damaged")
            self.attempt(self.good, "metrics")
        finally:
            path.write_bytes(before)
        self.attempt(dict(self.good, checksums={}), "packages")

    def test_atomic_interruption(self):
        from acceptance import save
        with TemporaryDirectory() as tmp:
            run = Path(tmp)
            save(run, {"complete": False})
            with patch("pathlib.Path.replace", side_effect=OSError("中断")), self.assertRaises(OSError):
                save(run, {"complete": True})
            self.assertIs(json.loads((run / "summary.json").read_text())["complete"], False)

    def test_comparison_must_be_complete(self):
        from compare_water import compare
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "pair.jsonl"
            raw = (self.run_dir / "comparison.jsonl").read_text()
            path.write_text(raw.splitlines()[0])
            with self.assertRaisesRegex(ValueError, "轮次"):
                compare(path)
            path.write_text(raw.replace('"success"', '"canceled"', 1))
            with self.assertRaisesRegex(ValueError, "请求或对账失败"):
                compare(path)
            path.write_text(raw.replace('"Queue": 0', '"Queue": 10', 1))
            with self.assertRaisesRegex(ValueError, "时序"):
                compare(path)

    def test_only_summary_changed(self):
        data = deepcopy(self.good)
        data["water"]["facts"][0]["receipt"] += 10
        self.attempt(data, "water")

    def tamper(self, group, change, field):
        data = deepcopy(self.good)
        path = self.run_dir / (group + ".json")
        before = path.read_bytes()
        try:
            evidence = data[group]
            change(evidence["processes"] if group == "limits" else evidence)
            path.write_text(json.dumps(evidence))
            self.attempt(data, group + ".*" + field)
        finally:
            path.write_bytes(before)

    def test_matching_but_incorrect_facts(self):
        for group, field, message in [
            ("water", "receipt", "11.*choice.*receipt"),
            ("limits", "current", "11.*left-0.*701.*current")
        ]:
            def wrong(record):
                record["facts"][0][field] += 10
            with self.subTest(group=group):
                self.tamper(group, wrong, message)

    def test_wrong_payment_or_projection(self):
        for field, value in [("number", "unknown-id"), ("number", "hot-0"), ("tenant", 22),
                             ("Amount", 40), ("Account", 702), ("ack", 0), ("report", True),
                             ("instruction", "bad"), ("MessageId", "00000000-0000-0000-0000-000000000000")]:
            with self.subTest(field=field, value=value):
                self.tamper("water", lambda x: x["facts"][0].update({field: value}), field)
        for field in ("MessageId", "instruction"):
            with self.subTest(field=field):
                self.tamper("limits", lambda x: x["facts"][1].update({field: x["facts"][0][field]}), field)

    def test_review_identity_and_decision(self):
        self.tamper("water", lambda x: x["manual"].update(completed=True), "later.*completed")
        self.tamper("water", lambda x: x["recovered"].update(id=x["manual"]["id"]), "meter-100.*review")
        self.tamper("water", lambda x: x["facts"][0].update(result="Matched"), "choice.*result")

    def test_same_count_cannot_replace_a_payment(self):
        self.tamper("limits", lambda x: x["facts"].__setitem__(1, x["facts"][0]), "left-0.*number")

    def test_swapped_instructions(self):
        def swap(record):
            first, other = record["facts"][:2]
            for row in (first, other):
                row.update(ackInstruction=row["instruction"], reportMessage=row["MessageId"])
            first["instruction"], other["instruction"] = other["instruction"], first["instruction"]
        self.tamper("water", swap, "choice.*instruction")

    def test_each_archived_fact(self):
        from water_facts import verify_facts
        water = deepcopy(self.good["water"])
        processes = deepcopy(self.good["limits"]["processes"])
        for group in (water, processes):
            for fact in group["facts"]:
                for field in ("receipt", "current", "Amount", "Account", "ack", "report", "tenant", "number",
                              "instruction", "MessageId"):
                    with self.subTest(payment=fact["number"], field=field):
                        old = fact[field]
                        fact[field] = "invalid" if isinstance(old, str) else old + 1
                        with self.assertRaises(ValueError):
                            verify_facts(water, processes)
                        fact[field] = old
        verify_facts(water, processes)
        self.assertEqual(water, self.good["water"])
        self.assertEqual(processes, self.good["limits"]["processes"])

    def test_registry_and_index_evidence(self):
        self.tamper("unique", lambda data: data.update(outcome="Unknown"), "回滚")
        self.tamper("unique", lambda data: data["facts"][0].update(receipt=400), "逐笔")
        self.tamper("registry", lambda data: data["Native"].update(cases=[]), "用例")
        self.tamper("registry", lambda data: data["Nex"]["sql"].update(page=["count"]), "计量")
