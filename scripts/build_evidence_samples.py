#!/usr/bin/env python3
"""Build every out-of-solution sample project referenced as `sample:` evidence in the public constructor baseline.

Runs inside the `close` gate after `dotnet pack Tracon.slnx -c Release` so a broken sample referenced as
constructor evidence fails the closing gate instead of waiting for a release build.
"""
from __future__ import annotations

import pathlib
import re
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
BASELINE = ROOT / "tests" / "Tracon.Core.UnitTests" / "Architecture" / "public-constructor-baseline.txt"
SLNX = ROOT / "Tracon.slnx"
PACKAGE_DIR = ROOT / "artifacts" / "package" / "release"
PACKAGE_VERSION_RE = re.compile(r"^Tracon\.Abstractions\.(.+)\.nupkg$")


def discover_evidence_sample_projects(root: pathlib.Path = ROOT) -> list[pathlib.Path]:
    """Return sorted unique sample `.csproj` paths referenced by `sample:` entries outside `Tracon.slnx`."""
    baseline = root / "tests" / "Tracon.Core.UnitTests" / "Architecture" / "public-constructor-baseline.txt"
    slnx_text = (root / "Tracon.slnx").read_text(encoding="utf-8") if (root / "Tracon.slnx").is_file() else ""
    projects: set[pathlib.Path] = set()

    for raw in baseline.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        parts = [part.strip() for part in line.split(" | ")]
        if len(parts) < 2 or not parts[1].startswith("sample:"):
            continue
        sample_file = root / parts[1][len("sample:"):]
        directory = sample_file.parent
        while directory != root and directory != directory.parent:
            found = sorted(directory.glob("*.csproj"))
            if found:
                rel = found[0].relative_to(root).as_posix()
                if rel not in slnx_text:
                    projects.add(found[0])
                break
            directory = directory.parent

    return sorted(projects)


def detect_packed_version(package_dir: pathlib.Path = PACKAGE_DIR) -> str:
    """Read the version of the most recently packed `Tracon.Abstractions` `.nupkg`."""
    if not package_dir.is_dir():
        raise RuntimeError(f"Package output directory not found: {package_dir}. Run dotnet pack first.")
    matches = [
        (path.stat().st_mtime_ns, m.group(1))
        for path in package_dir.iterdir()
        if (m := PACKAGE_VERSION_RE.match(path.name))
    ]
    if not matches:
        raise RuntimeError(f"No Tracon.Abstractions.*.nupkg found in {package_dir}.")
    matches.sort(key=lambda item: (item[0], item[1]))
    return matches[-1][1]


def main() -> int:
    projects = discover_evidence_sample_projects()
    if not projects:
        print("No out-of-solution evidence sample projects to build.")
        return 0

    version = detect_packed_version()
    print(f"Building {len(projects)} constructor-evidence sample project(s) against packed version {version}...")

    with tempfile.TemporaryDirectory(prefix="tracon-evidence-samples-") as tmp:
        tmp_path = pathlib.Path(tmp)
        nuget_config = tmp_path / "NuGet.config"
        nuget_config.write_text(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
            "<configuration>\n"
            "  <packageSources>\n"
            "    <clear />\n"
            f"    <add key=\"local-release\" value=\"{PACKAGE_DIR}\" />\n"
            "    <add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" />\n"
            "  </packageSources>\n"
            "</configuration>\n",
            encoding="utf-8",
        )
        packages_dir = tmp_path / "packages"
        version_prop = f"-p:TraconSamplePackageVersion={version}"

        for project in projects:
            rel = project.relative_to(ROOT).as_posix()
            print(f"  -> {rel}")
            restore = subprocess.run(
                [
                    "dotnet", "restore", str(project),
                    "--configfile", str(nuget_config),
                    "--packages", str(packages_dir),
                    version_prop,
                ],
                cwd=ROOT,
                check=False,
            )
            if restore.returncode != 0:
                return restore.returncode

            build = subprocess.run(
                [
                    "dotnet", "build", str(project),
                    "-c", "Release", "--no-restore",
                    version_prop,
                ],
                cwd=ROOT,
                check=False,
            )
            if build.returncode != 0:
                return build.returncode

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
