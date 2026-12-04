"""Read-only repository scans: sync copies, credentials, stale document references, XML and version drift."""
from __future__ import annotations

import json
import os
import pathlib
import re
import subprocess
import sys
import xml.etree.ElementTree as ElementTree
from collections.abc import Iterable, Sequence
from typing import TYPE_CHECKING

from .commands import (
    PUBLIC,
)
from .constants import (
    ROOT,
)

if TYPE_CHECKING:
    from .commands import (
        Extension,
    )


# A root that does not exist is skipped, so the public tree (where `docs` holds two
# contract directories) and the development repository run the same list.
SYNC_ROOTS = ("src", "tests", "samples", "docs")
SCAN_EXCLUDED_DIRS = {
    ".git", "artifacts", "node_modules", "dist", ".astro", ".vite", "wwwroot",
    "obj", "bin", "TestResults",
}
SYNC_NAME = re.compile(r".+ 2(?:\..+)?$")

# A markdown reference into the `docs/` tree, written OUTSIDE it. The negative lookbehind
# keeps `docs-site/src/content/docs/...` out: that is a SITE path, not a path in
# the `docs/` tree, and without the guard this gate produces dozens of false
# positives and gets switched off.
DOC_REFERENCE = re.compile(r"(?<![\w/-])docs" r"/[A-Za-z0-9._/\-]+\.md")
DOC_REFERENCE_ROOTS = ("src", "tests", "samples", "bench", "scripts", "docs-site", ".github")
# Metavariable filenames: an illustrative path in a template or in a comment.
# These never resolve and are not a defect.
DOC_REFERENCE_PLACEHOLDER = re.compile(r"(^|[-/])(NN|X|Y)([-.]|$)")
# A migration that already ran against a customer database is BYTE-FROZEN:
# the publishing gate rejects any change to it, a comment included. A stale
# reference inside such a file therefore cannot be repaired — measured, not
# assumed. The gate must not demand the impossible, so those directories are
# exempt; the comment stays true of the moment the migration shipped.
DOC_REFERENCE_FROZEN_DIR = re.compile(r"(^|[\\/])Migrations[A-Za-z]*[\\/]")
# 🚨 Two layers (2026-09-19). While a single pattern ran over a single scope, the gate was
# green and a REAL `ApiKeyGenerator` output sat in a record of a past run.
# There were two independent gaps and either one alone was enough: the pattern did not know
# the product's OWN key format (`ap_*`), and the scope never walked the trees that hold
# records of past runs - yet those are the only place where a generated credential
# gets pasted, because they carry real run output.
#
# Opening the scope to every pattern is NOT the fix: measured, 48 of 51 matches
# are localhost docker passwords, and flagging all of them would produce what the
# SYNTHETIC_MARKER comment below forbids. The difference is the SHAPE: a credential shape
# is never legitimate in a document, while a local setup phrase is the point of a run record.
#
# 🚨 This comment cannot spell the phrase out - the file goes through the gate's OWN scan and
# an example written in plain text turns the gate red on its own source. `gate_scan_test.py`
# writes its fixture in pieces for the same reason (`"Pass" + "word="`). Measured, and it happened.
CREDENTIAL_SHAPE_PATTERN = re.compile(
    r"sk-[a-z]+-[A-Za-z0-9_-]{24,}"
    r"|AVNS_[A-Za-z0-9]{12,}"
    # `ApiKeyGenerator`: `ap_` + tenant suffix (≤12) + `_` + base64url(32 bytes) = 43 characters.
    # The length is given EXACTLY: writing `{43,}` catches snake_case English text such as
    # `ap_on_total_source_code_size_for_...` - measured, 70+ false positives.
    r"|\bap_[a-z0-9]{1,12}_[A-Za-z0-9_-]{43}\b"
    r"|\bghp_[A-Za-z0-9]{36}\b"
    r"|\bAKIA[0-9A-Z]{16}\b"
    r"|\bAIza[A-Za-z0-9_-]{35}\b"
    r"|\bwhsec_[A-Za-z0-9]{24,}\b"
)
# The local setup phrase. It is searched for only in the code tree; in the records of past
# runs a docker password is no defect, it is a reproduction instruction.
LOCAL_CREDENTIAL_PATTERN = re.compile(r"(?:Password|pwd)=[^ \";']{6,}")
# Validating a secret scanner needs a fake credential.
# The exception is not HIDDEN, it is MARKED: a line that carries this marker is skipped and
# the number of skipped lines is reported.
SYNTHETIC_MARKER = "SYNTHETIC-CREDENTIAL"


def _walk_files(root: pathlib.Path, *, excluded_dirs: set[str] | None = None) -> Iterable[pathlib.Path]:
    excluded = SCAN_EXCLUDED_DIRS if excluded_dirs is None else excluded_dirs
    if not root.exists():
        return
    for directory, directories, files in os.walk(root):
        directories[:] = [name for name in directories if name not in excluded]
        directory_path = pathlib.Path(directory)
        for name in files:
            yield directory_path / name


def find_sync_copies(
    root: pathlib.Path = ROOT, roots: Sequence[str] = SYNC_ROOTS,
) -> list[pathlib.Path]:
    """Return file and directory names produced by cloud sync copy suffixes."""
    found: list[pathlib.Path] = []
    for relative_root in roots:
        base = root / relative_root
        if not base.exists():
            continue
        for directory, directories, files in os.walk(base):
            directories[:] = [name for name in directories if name not in {"node_modules", "obj", "bin"}]
            for name in (*directories, *files):
                if SYNC_NAME.fullmatch(name):
                    found.append(pathlib.Path(directory) / name)
    return sorted(found)


def find_secrets(root: pathlib.Path = ROOT, extension: Extension | None = None) -> tuple[list[str], int]:
    """Return matching path/line records and how many marked fixtures were skipped.

    🚨 The only way to test a secret SCANNER is to show it something shaped like a
    credential; the capacity harness deliberately uses a SYNTHETIC canary both in
    its redaction tests and in every run it makes (it connects to nothing). Those
    lines would turn this gate red.

    The fix is to MARK, not to hide: the line itself must carry SYNTHETIC_MARKER, so
    the exception stays visible in code review. The number of skipped lines is
    reported too - an exception list that grows silently is the same as having no gate.

    The scan has two layers (see CREDENTIAL_SHAPE_PATTERN). The shape scan runs
    everywhere, the trees of past-run records included; the local setup phrase is
    searched for only in the code tree."""
    found: list[str] = []
    skipped = 0
    # Records of past runs (the extension names them) carry the local setup phrase on purpose; only the
    # credential shape is searched for there - a real key that was missed once sat in exactly such a tree.
    record_dirs = frozenset((extension or PUBLIC).record_dirs)
    for path in _walk_files(root, excluded_dirs=SCAN_EXCLUDED_DIRS):
        try:
            lines = path.read_text(encoding="utf-8").splitlines()
        except (OSError, UnicodeDecodeError):
            continue
        relative = path.relative_to(root)
        patterns = [CREDENTIAL_SHAPE_PATTERN]
        if not record_dirs.intersection(relative.parts):
            patterns.append(LOCAL_CREDENTIAL_PATTERN)
        for line_number, line in enumerate(lines, 1):
            if not any(pattern.search(line) for pattern in patterns):
                continue
            if SYNTHETIC_MARKER in line:
                skipped += 1
                continue
            found.append(f"{relative}:{line_number}:{line}")
    return found, skipped


def find_stale_doc_references(
    root: pathlib.Path = ROOT, roots: Sequence[str] = DOC_REFERENCE_ROOTS,
) -> list[str]:
    """Return `path:line:reference` records for `docs/` targets that do not exist.

    A document under `docs/` is deleted or moved when its work is done, and the tooling
    that does it rewrites the references INSIDE `docs/`. Every reference OUTSIDE `docs/`
    — a migration comment, an analyzer release note that SHIPS in the package, a CI
    workflow — could be left pointing at a path that no longer exists.
    """
    found: list[str] = []
    for relative_root in roots:
        base = root / relative_root
        if not base.exists():
            continue
        for path in _walk_files(base, excluded_dirs=SCAN_EXCLUDED_DIRS):
            relative = path.relative_to(root)
            if DOC_REFERENCE_FROZEN_DIR.search(str(relative)):
                continue
            try:
                lines = path.read_text(encoding="utf-8").splitlines()
            except (OSError, UnicodeDecodeError):
                continue
            for line_number, line in enumerate(lines, 1):
                for reference in DOC_REFERENCE.findall(line):
                    name = pathlib.PurePosixPath(reference).stem
                    if DOC_REFERENCE_PLACEHOLDER.search(name):
                        continue
                    if (root / reference).exists():
                        continue
                    found.append(f"{relative}:{line_number}:{reference}")
    return sorted(found)


PUBLIC_SURFACE_AUDIT = pathlib.Path("scripts") / "public-surface-inventory.py"


def public_surface_violations(root: pathlib.Path = ROOT) -> list[str]:
    """Ratchet: public types with no external evidence, and stale justifications.

    A public type must be seen by a consumer (site page, sample, template, README),
    be a seam, or carry a written reason in
    `scripts/public-surface-reasons.tsv`. Without this scan the audit ran only when
    someone remembered it, and two unproven exception types slipped in twice.
    """
    script = root / PUBLIC_SURFACE_AUDIT
    if not script.is_file():
        return []
    # The audit's messages contain non-ASCII characters (`—`, `→`); pin UTF-8 on both ends
    # so a cp1252 console (Windows) cannot turn the audit itself into a crash.
    run = dict(cwd=root, capture_output=True, text=True, encoding="utf-8", check=False,
               env={**os.environ, "PYTHONUTF8": "1"})
    result = subprocess.run([sys.executable, str(script), "--check"], **run)
    if result.returncode == 0:
        return []
    found = [line for line in result.stderr.splitlines() if line.strip()]
    listing = subprocess.run([sys.executable, str(script), "--list", "unproven"], **run)
    for line in listing.stdout.splitlines():
        columns = line.split("\t")
        if len(columns) >= 2:
            found.append(f"{columns[1]}: public type without evidence ({columns[0]})")
    return found


CONTEXT7_CONFIG = pathlib.Path("context7.json")


def context7_version_drift(root: pathlib.Path = ROOT) -> list[str]:
    """The first `previousVersions` tag of `context7.json` must be the latest release.

    Context7 builds the versioned library ID from that tag. The release cut dates a
    CHANGELOG.md section; if the same commit leaves the tag behind, coding agents read
    an older release than the one consumers install. No `context7.json`, no check.
    """
    config_path = root / CONTEXT7_CONFIG
    if not config_path.is_file():
        return []
    try:
        config = json.loads(config_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exception:
        return [f"{CONTEXT7_CONFIG} could not be read: {exception}"]

    versions = config.get("previousVersions") if isinstance(config, dict) else None
    first = versions[0] if isinstance(versions, list) and versions else None
    tag = first.get("tag") if isinstance(first, dict) else first
    if not isinstance(tag, str) or not tag:
        return [f"{CONTEXT7_CONFIG}: the first item of `previousVersions` must be the tag of the latest release; no tag found"]

    sys.path.insert(0, str(ROOT / "scripts"))
    import changelog

    changelog_path = root / "CHANGELOG.md"
    latest = changelog.latest_released_version(
        changelog_path.read_text(encoding="utf-8")) if changelog_path.is_file() else None
    if latest is None:
        return [f"{CONTEXT7_CONFIG}: CHANGELOG.md has no dated version section; the tag could not be verified"]
    if tag != f"v{latest}":
        return [f"{CONTEXT7_CONFIG}: the first `previousVersions` tag is {tag}; the latest release in CHANGELOG.md is v{latest}"]
    return []


ASPIRE_SDK_PATTERN = re.compile(r'<Project\s+Sdk="Aspire\.AppHost\.Sdk/([^"]+)"')
ASPIRE_HOSTING_PATTERN = re.compile(r'<PackageVersion\s+Include="(Aspire\.Hosting\.[^"]+)"\s+Version="([^"]+)"')
CENTRAL_PACKAGES = pathlib.Path("Directory.Packages.props")


def aspire_sdk_drift(root: pathlib.Path = ROOT) -> list[str]:
    """The version in an Aspire app host's `Sdk=` attribute must equal every `Aspire.Hosting.*` package version.

    The SDK version is written in the project file, where a package update that edits the central
    package file does not look, so the two can part: a dependency bot's update raised the hosting
    package and left the attribute at the old version. A mismatch is a build warning or a start-up
    failure of the sample, never of a shipped package. No app host project, or no central package
    file, no check.
    """
    packages_path = root / CENTRAL_PACKAGES
    if not packages_path.is_file():
        return []
    hosting = {name: version for name, version in
               ASPIRE_HOSTING_PATTERN.findall(packages_path.read_text(encoding="utf-8"))}

    found: list[str] = []
    for path in sorted(_walk_files(root / "samples")):
        if path.suffix.lower() != ".csproj":
            continue
        match = ASPIRE_SDK_PATTERN.search(path.read_text(encoding="utf-8"))
        if match is None:
            continue
        relative = path.relative_to(root).as_posix()
        if not hosting:
            found.append(f"{relative}: Aspire.AppHost.Sdk {match.group(1)}, and {CENTRAL_PACKAGES} has no Aspire.Hosting.* package to match it")
            continue
        for name, version in sorted(hosting.items()):
            if version != match.group(1):
                found.append(f"{relative}: Aspire.AppHost.Sdk {match.group(1)}, but {name} is {version} in {CENTRAL_PACKAGES}")
    return found


UPGRADE_BASELINE_MANIFEST = pathlib.Path("tests", "Shared", "Upgrade", "UpgradeBaseline.json")


def upgrade_baseline_drift(root: pathlib.Path = ROOT) -> list[str]:
    """The upgrade gate's baseline must be the latest release.

    The gate builds the database of the last release and moves it to today's migrations. Its
    manifest names that release; a release cut that leaves the manifest behind keeps proving the
    upgrade from a version consumers no longer run. No manifest, no check.
    """
    manifest_path = root / UPGRADE_BASELINE_MANIFEST
    if not manifest_path.is_file():
        return []
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exception:
        return [f"{UPGRADE_BASELINE_MANIFEST} could not be read: {exception}"]

    version = manifest.get("version") if isinstance(manifest, dict) else None
    if not isinstance(version, str) or not version:
        return [f"{UPGRADE_BASELINE_MANIFEST}: no `version`"]

    sys.path.insert(0, str(ROOT / "scripts"))
    import changelog

    changelog_path = root / "CHANGELOG.md"
    latest = changelog.latest_released_version(
        changelog_path.read_text(encoding="utf-8")) if changelog_path.is_file() else None
    if latest is None:
        return [f"{UPGRADE_BASELINE_MANIFEST}: CHANGELOG.md has no dated version section; the baseline could not be verified"]
    if version != latest:
        return [f"{UPGRADE_BASELINE_MANIFEST}: the baseline is {version}; the latest release in CHANGELOG.md is {latest}. "
                f"`python3 scripts/upgrade_baseline.py --write` rewrites the baseline from the tag"]
    return []


XML_CONFIGURATION_SUFFIXES = frozenset({".config", ".props", ".targets", ".csproj"})


def find_malformed_xml(root: pathlib.Path = ROOT) -> list[str]:
    """Return `path: error` records for build and package configuration files that are not well-formed XML.

    An XML comment may not contain two hyphens in a row, and a command line such as `--dry-run` pasted into
    one makes every restore or build that reads the file fail. Such a rewrite compiles nowhere else, so this
    scan is the only place that sees it before a restore does."""
    found: list[str] = []
    for path in _walk_files(root):
        if path.suffix.lower() not in XML_CONFIGURATION_SUFFIXES:
            continue
        try:
            ElementTree.parse(path)
        except (ElementTree.ParseError, OSError) as error:
            found.append(f"{path.relative_to(root)}: {error}")
    return found


def scan(root: pathlib.Path = ROOT, extension: Extension = PUBLIC) -> int:
    """Run the synchronization-copy, secret, doc-reference, XML, public-surface, Context7-version, upgrade-baseline and Aspire-SDK scans, then the extension's own."""
    copies = find_sync_copies(root, (*SYNC_ROOTS, *extension.sync_roots))
    secrets, synthetic = find_secrets(root, extension)
    stale_docs = find_stale_doc_references(root, (*DOC_REFERENCE_ROOTS, *extension.doc_reference_roots))
    malformed_xml = find_malformed_xml(root)
    public_surface = public_surface_violations(root)
    context7 = context7_version_drift(root)
    upgrade_baseline = upgrade_baseline_drift(root)
    aspire_sdk = aspire_sdk_drift(root)
    extra = [(check.heading, list(check.violations(root))) for check in extension.scan_checks]
    if (not copies and not secrets and not stale_docs and not malformed_xml and not public_surface and not context7
            and not upgrade_baseline and not aspire_sdk and not any(violations for _, violations in extra)):
        print("Scan: ✅ clean"
              + (f" ({synthetic} marked synthetic credentials skipped)" if synthetic else ""))
        return 0

    if copies:
        print("Scan: ❌ sync copies")
        for path in copies:
            print(f"  {path.relative_to(root)}")
    if secrets:
        print("Scan: ❌ possible secret")
        for match in secrets[:20]:
            print(f"  {match}")
        if len(secrets) > 20:
            print(f"  … +{len(secrets) - 20}")
    if stale_docs:
        print("Scan: ❌ stale doc reference (the target file no longer exists)")
        for reference in stale_docs[:20]:
            print(f"  {reference}")
        if len(stale_docs) > 20:
            print(f"  … +{len(stale_docs) - 20}")
    if malformed_xml:
        print("Scan: ❌ configuration file is not well-formed XML (an XML comment cannot contain two hyphens in a row)")
        for violation in malformed_xml[:20]:
            print(f"  {violation}")
    if public_surface:
        print("Scan: ❌ public surface without evidence — make the type `internal`, mention it by name in a guide, "
              "or write a reason in `scripts/public-surface-reasons.tsv`")
        for violation in public_surface:
            print(f"  {violation}")
    if context7:
        print("Scan: ❌ Context7 version drift — a release cut also updates the `context7.json` tag")
        for violation in context7:
            print(f"  {violation}")
    if upgrade_baseline:
        print("Scan: ❌ the upgrade gate baseline is behind the latest release — a release cut also moves the baseline forward")
        for violation in upgrade_baseline:
            print(f"  {violation}")
    if aspire_sdk:
        print("Scan: ❌ Aspire SDK version drift — the app host's `Sdk=` version moves with the `Aspire.Hosting.*` packages")
        for violation in aspire_sdk:
            print(f"  {violation}")
    for heading, violations in extra:
        if violations:
            print(f"Scan: ❌ {heading}")
            for violation in violations[:20]:
                print(f"  {violation}")
            if len(violations) > 20:
                print(f"  … +{len(violations) - 20}")
    return 1
