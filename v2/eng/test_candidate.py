"""检查候选交接不会覆盖已有版本，包括内容不同、部分缺失和额外文件。"""
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from candidate_evidence import stage


class CandidateTests(unittest.TestCase):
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
