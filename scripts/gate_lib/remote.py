"""`remote-state`: the published packages, the `next` CI run and the branch distance, read over the network."""
from __future__ import annotations

import pathlib
import subprocess
import sys
from collections.abc import Callable

from .commands import (
    _generic_tag_hint,
)
from .constants import (
    ROOT,
)
from .packages import (
    packable_project_ids,
)


STABILITY_WORKFLOW = "stability.yml"
"""The scheduled workflow of the public repository that runs `stability` (see `.github/workflows`)."""


def _tag_exists(root: pathlib.Path, tag: str) -> bool:
    try:
        return subprocess.run(
            ["git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}"], cwd=root, capture_output=True, check=False,
        ).returncode == 0
    except OSError:
        return False


def _cut_commit(root: pathlib.Path, cut: str) -> str | None:
    """The commit that first wrote the dated `## [<cut>] - <date>` heading of CHANGELOG.md, or `None` when git cannot say.

    The cut commit is the one the tag run packs, so the package set of a release that waits for its tag is the set
    this commit held."""
    try:
        result = subprocess.run(
            ["git", "log", "--reverse", "--format=%H", f"-S## [{cut}] - ", "--", "CHANGELOG.md"],
            cwd=root, capture_output=True, text=True, timeout=30, check=False,
        )
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode != 0:
        return None
    commits = result.stdout.split()
    return commits[0] if commits else None


def _untagged_release_state(
    root: pathlib.Path, baseline: str, tag_hint: Callable[[str], str],
) -> int:
    """A cut waits for its tag: say whether it is still waiting to be published, or published and left untagged.

    Fails only for a proven gap: nuget.org answered and has packages of the cut, yet the tag does not exist.
    Nothing on nuget.org yet is a plain fact (the release is cut and the publish run comes next); a nuget.org that
    does not answer is a warning."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes
    import remote_state

    changelog_path = root / "CHANGELOG.md"
    cut = breaking_changes.pending_cut(changelog_path, baseline) if changelog_path.is_file() else None
    tag = f"{breaking_changes.TAG_PREFIX}{cut}"
    if cut is None or _tag_exists(root, tag):
        return 0

    # The set the cut commit held, not the working tree's: a project added after the cut is not part of the release,
    # and counting it would call a complete publish half done.
    cut_commit = _cut_commit(root, cut)
    package_ids = remote_state.packable_ids_at(root, cut_commit) if cut_commit else None

    if not package_ids:
        print(f"⚠️ The tree of the commit that cut {cut} could not be read; the package set came from the working tree.")
        package_ids = packable_project_ids(root)

    state = remote_state.release_state(package_ids, cut)

    if state.published:
        print(f"❌ {tag} is on nuget.org ({state.published}/{len(package_ids)} packages) but has no tag. {tag_hint(cut)}")
        if state.missing:
            print(f"   {len(state.missing)} packages are not there: the publish run stopped half way; run its failed job again "
                  f"(a new run of the same version would build new bytes): {', '.join(state.missing)}")
        return 1
    if state.unreachable:
        print(f"⚠️ {tag} is cut and has no tag; nuget.org was not reachable ({len(state.unreachable)}/{len(package_ids)} "
              "packages could not be read), so it is not known whether it was published.")
        return 0
    print(f"ℹ️ {tag} is cut and waits to be published: none of its packages is on nuget.org yet, and it has no tag.")
    return 0


def remote_state_check(
    root: pathlib.Path = ROOT,
    ci_remote: str = "origin",
    tag_hint: Callable[[str], str] = _generic_tag_hint,
) -> int:
    """Reads what only the remote knows: did the last release tag reach nuget.org, and what did the last CI run say.

    Fails only for a proven gap: nuget.org answered and a package the release tag should have pushed is not
    there, or a cut release is on nuget.org and has no tag. Everything the run cannot read (no network, no `gh`)
    is a warning, so a closing run offline still finishes, and a red CI run is a warning because the branch may
    be mid-repair.
    """
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes
    import remote_state

    exit_code = 0

    try:
        version = breaking_changes.resolve_baseline(root)
    except breaking_changes.BaselineError as exception:
        print(f"⚠️ The last release tag could not be resolved; the nuget.org check was skipped: {exception}")
        version = None

    if version is not None:
        # The set the tag held, not the working tree's: a project added since is not part of that release.
        package_ids = remote_state.packable_ids_at(root, f"{breaking_changes.TAG_PREFIX}{version}")

        if not package_ids:
            print(f"⚠️ The tree of tag v{version} could not be read; the package set came from the working tree.")
            package_ids = packable_project_ids(root)

        state = remote_state.release_state(package_ids, version)

        if state.missing:
            print(f"❌ Tag v{version} exists but {len(state.missing)} packages are missing on nuget.org: {', '.join(state.missing)}")
            print("   The tag run may have stopped half way; check the related Actions run. The tag does not move: a fix ships under the next number.")
            exit_code = 1

        if state.unreachable:
            print(f"⚠️ nuget.org was not reachable ({len(state.unreachable)}/{len(package_ids)} packages could not be read); the release check is incomplete.")

        if not state.missing and not state.unreachable:
            print(f"✅ v{version}: all {state.published} packages are on nuget.org")

        exit_code = max(exit_code, _untagged_release_state(root, version, tag_hint))

    # The public CI decides on `next`; `main` only follows a commit of it that passed.
    ci = remote_state.ci_state(root, ci_remote)
    branch = remote_state.CI_BRANCH

    if ci is None:
        print(f"ℹ️ No decided CI run could be read for '{ci_remote}' on {branch} (no gh, no session or access, no network, or all runs were skipped).")
    elif ci.is_red:
        print(f"⚠️ The last CI run of '{ci_remote}' on {branch} is red ({ci.conclusion}, {ci.sha}): {ci.url}")
    elif ci.status == "completed" and ci.conclusion == "success":
        print(f"✅ The last CI run of '{ci_remote}' on {branch} is green ({ci.sha})")
    else:
        print(f"ℹ️ The last CI run of '{ci_remote}' on {branch} has not decided yet: {ci.status} {ci.conclusion}".rstrip() + f" ({ci.sha})")

    # How far the promoted branch is behind the one CI decides on, and what the next promotion would move it to. Information
    # only: a `main` that waits is the model working, and the mirror's own run promotes it.
    slug = remote_state.repository_slug(root, ci_remote)
    promotion = remote_state.promotion_state(slug) if slug else None
    promoted = remote_state.PROMOTED_BRANCH

    if promotion is None:
        print(f"ℹ️ How far {promoted} is behind {branch} on '{ci_remote}' could not be read (no network, or the GitHub API did not answer).")
    elif promotion.behind == 0:
        print(f"✅ {promoted} is level with {branch} on '{ci_remote}'")
    elif promotion.candidate:
        print(f"ℹ️ {promoted} is {promotion.behind} commit(s) behind {branch} on '{ci_remote}'; the newest green commit awaiting promotion is {promotion.candidate[:8]}")
    else:
        print(f"ℹ️ {promoted} is {promotion.behind} commit(s) behind {branch} on '{ci_remote}'; no commit of {branch} has a green run yet, so nothing can be promoted")

    # The weekly stability run (`stability.yml`) is a warning only: a red one means the tests are unstable.
    # A scheduled workflow runs on the default branch, which is `main`.
    stability = remote_state.ci_state(root, ci_remote, branch=remote_state.PROMOTED_BRANCH, workflow=STABILITY_WORKFLOW)

    if stability is None:
        print(f"ℹ️ No decided stability run could be read for '{ci_remote}' (it has not run yet, or there is no gh or no network).")
    elif stability.is_red:
        print(f"⚠️ The last stability run of '{ci_remote}' is red ({stability.conclusion}, {stability.sha}): {stability.url}")
        print("   The tests are unstable: fix the instability first (the report is in the `stability-report` artifact).")
    elif stability.status == "completed" and stability.conclusion == "success":
        print(f"✅ The last stability run of '{ci_remote}' is green ({stability.sha})")
    else:
        print(f"ℹ️ The last stability run of '{ci_remote}' has not decided yet: {stability.status} {stability.conclusion}".rstrip())

    return exit_code
