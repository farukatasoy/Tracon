"""Unit tests for `scripts/build_evidence_samples.py`."""
from __future__ import annotations

import pathlib
import tempfile
import unittest

import build_evidence_samples


class BuildEvidenceSamplesTest(unittest.TestCase):
    def test_discovers_only_out_of_solution_sample_projects(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            (root / "Tracon.slnx").write_text("<Project Path=\"samples/InSln/InSln.csproj\" />\n", encoding="utf-8")
            (root / "samples" / "InSln").mkdir(parents=True)
            (root / "samples" / "InSln" / "InSln.csproj").write_text("<Project />\n", encoding="utf-8")
            (root / "samples" / "InSln" / "Program.cs").write_text("// in sln\n", encoding="utf-8")
            (root / "samples" / "OutSln").mkdir(parents=True)
            (root / "samples" / "OutSln" / "OutSln.csproj").write_text("<Project />\n", encoding="utf-8")
            (root / "samples" / "OutSln" / "Demo.cs").write_text("// out sln\n", encoding="utf-8")
            baseline = root / "tests" / "Tracon.Core.UnitTests" / "Architecture" / "public-constructor-baseline.txt"
            baseline.parent.mkdir(parents=True)
            baseline.write_text(
                "# comment\n"
                "Tracon.Abstractions:Tracon.A | sample:samples/InSln/Program.cs | reason\n"
                "Tracon.Abstractions:Tracon.B | sample:samples/OutSln/Demo.cs | reason\n"
                "Tracon.Abstractions:Tracon.C | doc:guides/foo.md | reason\n",
                encoding="utf-8",
            )

            found = build_evidence_samples.discover_evidence_sample_projects(root)

        self.assertEqual([p.relative_to(root).as_posix() for p in found], ["samples/OutSln/OutSln.csproj"])

    def test_detect_packed_version_reads_latest_abstractions_nupkg(self):
        with tempfile.TemporaryDirectory() as tmp:
            pkg_dir = pathlib.Path(tmp)
            (pkg_dir / "Tracon.Abstractions.1.0.0-alpha.1.nupkg").write_bytes(b"")
            (pkg_dir / "Tracon.Abstractions.1.0.0-alpha.2.nupkg").write_bytes(b"")

            self.assertEqual(build_evidence_samples.detect_packed_version(pkg_dir), "1.0.0-alpha.2")


if __name__ == "__main__":
    unittest.main()
