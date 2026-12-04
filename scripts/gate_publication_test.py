"""Tests of publication: the dispatch workflow, the version stamp, nuget.org checks and the untagged release state."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class DispatchReleaseWorkflowTests(unittest.TestCase):
    """The shape of a release in `ci.yml`: one manual run on `main` builds, tests, rehearses and publishes; the tag
    comes afterwards and only writes the release page."""

    PUBLISH_CONDITION = (
        "github.event_name == 'workflow_dispatch' && inputs.publish && inputs.version != '' "
        "&& github.ref == 'refs/heads/main'")

    def setUp(self):
        self.text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        self.jobs = _ci_jobs(self.text)
        self.uncommented = "\n".join(line for line in self.text.splitlines() if not line.lstrip().startswith("#"))

    def test_the_manual_trigger_takes_a_version_and_a_publish_switch_that_defaults_to_off(self):
        block = re.search(r"(?m)^  workflow_dispatch:\n((?:    .*\n)+)", self.uncommented + "\n")

        self.assertIsNotNone(block)
        self.assertRegex(block.group(1), r"(?m)^      version:\n(?:        .*\n)*?        type: string\n(?:        .*\n)*?        default: ''")
        self.assertRegex(block.group(1), r"(?m)^      publish:\n(?:        .*\n)*?        type: boolean\n(?:        .*\n)*?        default: false")

    def test_the_tag_trigger_stays_because_the_release_page_is_written_by_the_tag_run(self):
        self.assertRegex(self.uncommented, r"(?m)^on:\n  push:\n    branches: \[next\]\n    tags: \['v\*'\]")

    def test_a_push_to_main_starts_no_run_because_next_is_where_the_run_decides(self):
        """The mirror pushes to `next` and `main` only follows a commit that passed here: a run on `main` would
        repeat a verdict `next` already gave, and a branch list that gained `main` again would double every run."""
        push = re.search(r"(?m)^on:\n  push:\n    branches: \[([^\]]*)\]", self.uncommented)

        self.assertIsNotNone(push)
        self.assertEqual(["next"], [name.strip() for name in push.group(1).split(",")])
        self.assertRegex(self.uncommented, r"(?m)^  pull_request:\n    branches: \[main\]\n")

    def test_the_site_job_runs_on_next_and_on_a_manual_run_on_main_and_never_for_a_pull_request(self):
        condition = self.jobs["site"]["if"]

        self.assertIn("refs/heads/next", condition)
        self.assertIn("refs/heads/main", condition)
        self.assertIn("github.event_name != 'pull_request'", condition)

    def test_only_the_two_publish_jobs_and_the_site_job_name_main_in_a_condition(self):
        """A job that waits for `main` runs only in a manual run there; naming it anywhere else would mean a push to
        `main` is expected to start work, which it does not."""
        named = {name for name, job in self.jobs.items() if "refs/heads/main" in (job.get("if") or "")}

        self.assertEqual({"publish", "npm-publish", "site"}, named)

    def test_a_tag_run_does_not_build_and_so_runs_nothing_that_needs_the_build(self):
        self.assertIn("!startsWith(github.ref, 'refs/tags/')", self.jobs["build"]["if"])
        self.assertIn(CANONICAL_REPO_CONDITION, self.jobs["build"]["if"])
        for name, job in self.jobs.items():
            if name not in ("build", "github-release"):
                with self.subTest(job=name):
                    self.assertNotIn(
                        "refs/tags", " ".join(filter(None, [job["if"]])),
                        f"`{name}` must not carry its own tag condition: only `build` skips on a tag")
                    self.assertNotIn("startsWith(github.ref", job["if"] or "")

    def test_the_two_publish_jobs_run_only_in_a_manual_run_on_main_that_asks_to_publish(self):
        for name in ("publish", "npm-publish"):
            with self.subTest(job=name):
                self.assertEqual(self.jobs[name]["if"], self.PUBLISH_CONDITION)

    def test_the_release_page_is_written_only_by_a_tag_run_and_waits_for_nothing(self):
        job = self.jobs["github-release"]

        self.assertEqual(job["needs"], [])
        self.assertEqual(job["if"], f"{CANONICAL_REPO_CONDITION} && startsWith(github.ref, 'refs/tags/v')")
        self.assertNotIn("workflow_dispatch", job["if"])

    def test_no_job_but_the_release_page_is_decided_by_a_tag_name_any_more(self):
        publishing = "\n".join(
            block for block in (_job_block(self.uncommented, name) for name in ("publish", "npm-publish")))

        self.assertNotIn("refs/tags", publishing)
        self.assertNotIn("GITHUB_REF", publishing)
        self.assertNotIn("github.ref_name", publishing)

    def test_publishing_still_waits_for_every_test_job_and_every_matrix_leg_and_the_rehearsal(self):
        tests = {name for name in self.jobs if name.startswith("test-")}
        legs = {"postgres-matrix", "sqlserver-matrix", "sqlite-floor", "culture-matrix"}
        needs = set(self.jobs["publish"]["needs"])

        self.assertGreaterEqual(len(tests), 8)
        self.assertEqual(sorted((tests | legs | {"release-dryrun", "npm-publish"}) - needs), [])
        # npm goes first and NuGet last, the channel with no way back.
        self.assertIn("npm-publish", self.jobs["publish"]["needs"])
        self.assertTrue(legs <= set(self.jobs["npm-publish"]["needs"]))
        self.assertIn("release-dryrun", self.jobs["npm-publish"]["needs"])
        self.assertNotIn("publish", self.jobs["npm-publish"]["needs"])

    def test_an_input_is_only_ever_handed_over_as_an_environment_value(self):
        """An input pasted into a script could close a string and add a command; as an environment value it is data."""
        pasted = [line for line in self.uncommented.splitlines() if "${{ inputs." in line]

        self.assertGreaterEqual(len(pasted), 4)
        for line in pasted:
            with self.subTest(line=line.strip()):
                self.assertRegex(line, r"^\s+[A-Z_]+: \$\{\{ inputs\.(?:version|publish) \}\}$")
        for name in ("build", "release-dryrun", "npm-publish"):
            with self.subTest(job=name):
                self.assertIn("RELEASE_VERSION: ${{ inputs.version }}", _job_block(self.uncommented, name))

    def test_the_stamp_step_hands_the_branch_over_so_a_publishing_run_off_main_stops_early(self):
        step = re.search(r"- name: Stamp the release version\n(.*?)(?=\n      #|\n      - name:|\Z)",
                         _job_block(self.uncommented, "build"), re.DOTALL)

        self.assertIsNotNone(step)
        self.assertIn("RELEASE_REF: ${{ github.ref }}", step.group(1))
        self.assertIn('--ref "$RELEASE_REF"', step.group(1))

    def test_a_step_output_is_only_ever_handed_over_as_an_environment_value(self):
        """A step output pasted into a script is data that became code; the value is handed over as `KEY: value`."""
        pasted = [line for line in self.uncommented.splitlines() if "${{ steps." in line]

        self.assertGreaterEqual(len(pasted), 1)
        for line in pasted:
            with self.subTest(line=line.strip()):
                self.assertRegex(line, r"^\s+[A-Za-z_]+: \$\{\{ steps\.[\w-]+\.outputs\.[\w-]+ \}\}$")

    def test_the_build_stamps_before_it_builds_and_the_rehearsal_checks_the_same_version(self):
        build = _job_block(self.uncommented, "build")
        dryrun = _job_block(self.uncommented, "release-dryrun")

        self.assertLess(build.index("gate.py release-version"), build.index("dotnet build Tracon.slnx"))
        self.assertIn('--env-file "$GITHUB_ENV"', build)
        self.assertIn('--package-version "$RELEASE_VERSION"', dryrun)
        self.assertIn("if [ -n \"$RELEASE_VERSION\" ]", dryrun)

    def test_the_rehearsal_restores_the_tool_project_before_the_notice_check_reads_the_nuget_folder(self):
        """The notice of the packed tool reads licence texts from the NuGet folder; a job that packs nothing starts with none."""
        dryrun = _job_block(self.uncommented, "release-dryrun")

        self.assertIn("dotnet restore src/Tracon.Cli/Tracon.Cli.csproj", dryrun)
        self.assertLess(
            dryrun.index("dotnet restore src/Tracon.Cli/Tracon.Cli.csproj"),
            dryrun.index("python3 scripts/gate.py release --dry-run --package-directory"))

    def test_nuget_is_checked_before_the_login_and_the_release_page_after_the_publication_is_checked(self):
        publish = _job_block(self.uncommented, "publish")
        release = _job_block(self.uncommented, "github-release")

        self.assertLess(publish.index("gate.py verify-packages"), publish.index("gate.py publish-guard"))
        self.assertLess(publish.index("gate.py publish-guard"), publish.index("NuGet/login@"))
        self.assertLess(release.index("gate.py verify-published"), release.index("gh release create"))
        self.assertIn('npm view "@tracon/client@$version" version', release)

    def test_a_version_already_on_npm_at_the_first_attempt_stops_the_job_and_only_a_later_attempt_skips(self):
        """Another run published it from another build: skipping would mix two builds under one version."""
        step = re.search(
            r"- name: Check whether the version is already published\n(.*?)(?=\n      #|\n      - name:)",
            self.uncommented, re.DOTALL)

        self.assertIsNotNone(step)
        body = step.group(1)
        self.assertIn("RUN_ATTEMPT: ${{ github.run_attempt }}", body)
        self.assertIn('if [ "$RUN_ATTEMPT" = "1" ]; then', body)
        refuse = body.index('if [ "$RUN_ATTEMPT" = "1" ]')
        self.assertLess(body.index("exit 1"), body.index('echo "value=true"'))
        self.assertLess(refuse, body.index('echo "value=true"'))
        # The version reaches the script through the environment, like the inputs it comes from.
        self.assertIn("RELEASE_VERSION: ${{ steps.version.outputs.value }}", body)
        self.assertNotIn("${{ steps.version.outputs.value }}\"", body)

    def test_the_ordinary_rehearsal_comment_does_not_promise_a_tag_first_flow(self):
        self.assertNotIn("push --atomic", self.text)


class ReleaseVersionStampTests(unittest.TestCase):
    """`release-version`: the version input of a manual run becomes `MinVerVersionOverride`, or the run stops."""

    def _stamp(self, version: str, publish: str = "false"):
        with tempfile.TemporaryDirectory() as directory:
            env_file = pathlib.Path(directory) / "github-env"
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                code = gate.stamp_release_version(version, publish, env_file)
            written = env_file.read_text(encoding="utf-8") if env_file.exists() else ""
        return code, written, out.getvalue()

    def test_a_release_version_is_written_as_the_override_line(self):
        code, written, _ = self._stamp("1.0.0-preview.11")

        self.assertEqual(code, 0)
        self.assertEqual(written, "MinVerVersionOverride=1.0.0-preview.11\n")

    def test_the_shape_is_the_one_the_rehearsal_enforces(self):
        self.assertEqual(
            gate.release_version_line("1.0.0-preview.7", publish=False)[0], "MinVerVersionOverride=1.0.0-preview.7")
        for wrong in ("1.0.0", "1.0.0-preview.", "v1.0.0-preview.1", "2.0.0-preview.1", " 1.0.0-preview.1",
                      "1.0.0-preview.1 ", "1.0.0-preview.1\n", "1.0.0-preview.1\nGITHUB_TOKEN=x", "1.0.0-rc.1"):
            with self.subTest(version=wrong):
                line, error = gate.release_version_line(wrong, publish=False)

                self.assertIsNone(line)
                self.assertIn("is not a release version", error)

    def test_a_refused_version_writes_nothing_and_exits_1(self):
        code, written, out = self._stamp("1.0.0-preview.1\nGITHUB_TOKEN=x")

        self.assertEqual(code, 1)
        self.assertEqual(written, "")
        self.assertIn("❌", out)

    def test_an_empty_version_is_an_ordinary_run_and_writes_nothing(self):
        code, written, out = self._stamp("")

        self.assertEqual(code, 0)
        self.assertEqual(written, "")
        self.assertIn("ordinary run", out)

    def test_a_run_asked_to_publish_needs_a_version(self):
        code, written, out = self._stamp("", publish="true")

        self.assertEqual(code, 1)
        self.assertEqual(written, "")
        self.assertIn("needs a release version", out)

    def test_the_publish_flag_reads_the_text_the_workflow_passes(self):
        self.assertIsNotNone(gate.release_version_line("", publish=True)[1])
        for text in ("", "false", "False", "no"):
            with self.subTest(text=text):
                self.assertEqual(self._stamp("", publish=text)[0], 0)
        self.assertEqual(self._stamp("", publish=" TRUE ")[0], 1)

    def test_the_command_appends_to_the_file_and_keeps_what_was_there(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = pathlib.Path(directory) / "github-env"
            env_file.write_text("A=1\n", encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()):
                code = gate.main(["release-version", "1.0.0-preview.2", "--env-file", str(env_file)])

            self.assertEqual(code, 0)
            self.assertEqual(env_file.read_text(encoding="utf-8"), "A=1\nMinVerVersionOverride=1.0.0-preview.2\n")

    def test_a_run_asked_to_publish_from_another_branch_than_main_stops_before_it_builds(self):
        # The publish jobs only run on main, so such a run would build and test everything and then publish nothing.
        for ref in ("refs/heads/next", "refs/heads/feature/x", "refs/tags/v1.0.0-preview.2", "main", "refs/heads/main2"):
            with self.subTest(ref=ref):
                line, error = gate.release_version_line("1.0.0-preview.2", publish=True, ref=ref)

                self.assertIsNone(line)
                self.assertIn("must start from main", error)
                self.assertIn(ref, error)

    def test_main_a_rehearsal_and_a_missing_ref_are_not_refused(self):
        self.assertEqual(
            gate.release_version_line("1.0.0-preview.2", publish=True, ref="refs/heads/main")[0],
            "MinVerVersionOverride=1.0.0-preview.2")
        # A rehearsal (publish false) may run from any branch; so may a caller that gives no ref (a local run).
        for publish, ref in ((False, "refs/heads/next"), (False, "refs/heads/main"), (True, None), (True, "")):
            with self.subTest(publish=publish, ref=ref):
                self.assertIsNone(gate.release_version_line("1.0.0-preview.2", publish=publish, ref=ref)[1])

    def test_the_command_refuses_a_publishing_run_on_another_branch_and_writes_nothing(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = pathlib.Path(directory) / "github-env"
            with contextlib.redirect_stdout(io.StringIO()) as output:
                code = gate.main([
                    "release-version", "1.0.0-preview.2", "--publish", "true", "--ref", "refs/heads/next",
                    "--env-file", str(env_file)])

            self.assertEqual(code, 1)
            self.assertFalse(env_file.exists())
            self.assertIn("must start from main", output.getvalue())


class NuGetPublicationTests(unittest.TestCase):
    """`publish-guard` and `verify-published`: what nuget.org already holds decides the next step."""

    COMMIT = "a" * 40
    OTHER = "b" * 40
    IDS = ("Tracon.Core", "Tracon")

    @staticmethod
    def _fetcher(answers: dict[str, object]):
        """`answers`: package id (lower case) -> a commit, "absent" or "down"."""
        def fetch(url: str) -> tuple[int | None, str]:
            package = url.rsplit("/", 1)[1].removesuffix(".nuspec")
            answer = answers[package]
            if answer == "absent":
                return 404, ""
            if answer == "down":
                return None, ""
            return _nuspec_answer(answer)
        return fetch

    def _directory(self, root: pathlib.Path, *, commit: str | None = None) -> pathlib.Path:
        directory = root / "verified"
        directory.mkdir()
        (directory / gate.PACKAGE_MANIFEST_NAME).write_text(json.dumps({
            "version": "1.0.0-preview.3", "commit": commit or self.COMMIT,
            "packages": [{"id": package, "file": f"{package}.nupkg"} for package in self.IDS]}), encoding="utf-8")
        return directory

    def _guard(self, answers: dict[str, object]):
        with tempfile.TemporaryDirectory() as temp:
            directory = self._directory(pathlib.Path(temp))
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                code = gate.publish_guard(directory, fetcher=self._fetcher(answers))
        return code, out.getvalue()

    def test_a_version_nuget_does_not_have_yet_may_be_pushed(self):
        code, text = self._guard({"tracon.core": "absent", "tracon": "absent"})

        self.assertEqual(code, 0, text)
        self.assertIn("none of the 2 packages is on nuget.org yet", text)

    def test_a_job_run_again_after_a_partial_push_may_go_on(self):
        code, text = self._guard({"tracon.core": self.COMMIT, "tracon": "absent"})

        self.assertEqual(code, 0, text)
        self.assertIn("1 of 2 packages are already on nuget.org from this commit", text)

    def test_a_package_of_another_build_stops_the_push_and_names_the_commit(self):
        code, text = self._guard({"tracon.core": self.COMMIT, "tracon": self.OTHER})

        self.assertEqual(code, 1)
        self.assertIn(f"Tracon names {self.OTHER}", text)
        self.assertNotIn("Tracon.Core names", text)

    def test_a_package_that_names_no_commit_is_not_this_build(self):
        code, text = self._guard({"tracon.core": None, "tracon": "absent"})

        self.assertEqual(code, 1)
        self.assertIn("(no commit)", text)

    def test_nuget_not_answering_stops_the_push_instead_of_guessing(self):
        code, text = self._guard({"tracon.core": "absent", "tracon": "down"})

        self.assertEqual(code, 1)
        self.assertIn("could not say whether version 1.0.0-preview.3 is already there", text)

    def test_a_manifest_that_names_no_commit_or_packages_stops_the_push(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = pathlib.Path(temp)
            (directory / gate.PACKAGE_MANIFEST_NAME).write_text(json.dumps({"version": "1.0.0-preview.3"}), encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as out:
                code = gate.publish_guard(directory, fetcher=lambda url: self.fail("nothing may be asked"))

        self.assertEqual(code, 1)
        self.assertIn("does not name a version, a commit and the packages", out.getvalue())

    def test_the_guard_asks_for_the_version_and_the_package_ids_of_the_manifest(self):
        seen: list[str] = []

        def fetch(url: str) -> tuple[int | None, str]:
            seen.append(url)
            return 404, ""

        with tempfile.TemporaryDirectory() as temp:
            directory = self._directory(pathlib.Path(temp))
            with contextlib.redirect_stdout(io.StringIO()):
                gate.publish_guard(directory, fetcher=fetch)

        self.assertEqual([url.split("/v3-flatcontainer/")[1] for url in seen], [
            "tracon.core/1.0.0-preview.3/tracon.core.nuspec", "tracon/1.0.0-preview.3/tracon.nuspec"])

    def _verify(self, answers: dict[str, object]):
        out = io.StringIO()
        with mock.patch.object(gate, "packable_project_ids", return_value=list(self.IDS)), \
                contextlib.redirect_stdout(out):
            code = gate.verify_published("1.0.0-preview.3", self.COMMIT, fetcher=self._fetcher(answers))
        return code, out.getvalue()

    def test_a_published_version_from_the_tagged_commit_opens_the_release_page(self):
        code, text = self._verify({"tracon.core": self.COMMIT, "tracon": self.COMMIT.upper()})

        self.assertEqual(code, 0, text)
        self.assertIn(f"all 2 packages are on nuget.org and name commit {self.COMMIT}", text)

    def test_a_missing_a_foreign_and_an_unreadable_package_each_keep_the_page_closed(self):
        for answers, expected in (
            ({"tracon.core": self.COMMIT, "tracon": "absent"}, "not on nuget.org: Tracon"),
            ({"tracon.core": self.COMMIT, "tracon": self.OTHER}, f"Tracon names {self.OTHER}, not {self.COMMIT}"),
            ({"tracon.core": self.COMMIT, "tracon": "down"}, "nuget.org could not be read for Tracon"),
        ):
            with self.subTest(expected=expected):
                code, text = self._verify(answers)

                self.assertEqual(code, 1)
                self.assertIn(expected, text)


class UntaggedReleaseStateTests(unittest.TestCase):
    """`remote-state`: a cut release that nuget.org has but the repository has no tag for is red."""

    CHANGELOG = (
        "# Changelog\n\n## [Unreleased]\n\n## [1.0.0-preview.3] - 2026-10-01\n- a\n"
        "## [1.0.0-preview.2] - 2026-09-20\n- y\n")

    def _check(
        self, cut_state, *, changelog: str | None = None, tag_exists: bool = False, hint=None,
        tree_ids=("A", "B"), cut_ids: tuple[str, ...] | None = ("A", "B"), asked_for=None,
    ):
        """`cut_ids` is the package set of the cut commit (None: git cannot say); `asked_for` collects the ids
        the cut was looked up with."""
        sys.path.insert(0, str(ROOT / "scripts"))
        breaking_changes = importlib.import_module("breaking_changes")
        remote_state = importlib.import_module("remote_state")
        published = remote_state.ReleaseState("1.0.0-preview.2", (), (), 2)

        def release_state(ids, version, **kwargs):
            if version != "1.0.0-preview.2" and asked_for is not None:
                asked_for.append(list(ids))
            return published if version == "1.0.0-preview.2" else cut_state

        def packable_ids_at(root, ref, **kwargs):
            if ref == "cut-commit":
                return None if cut_ids is None else list(cut_ids)
            return ["A", "B"]

        out = io.StringIO()
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            (root / "CHANGELOG.md").write_text(changelog or self.CHANGELOG, encoding="utf-8")
            with mock.patch.object(breaking_changes, "resolve_baseline", return_value="1.0.0-preview.2"), \
                    mock.patch.object(remote_state, "packable_ids_at", side_effect=packable_ids_at), \
                    mock.patch.object(remote_state, "release_state", side_effect=release_state), \
                    mock.patch.object(remote_state, "ci_state", return_value=None), \
                    mock.patch.object(gate, "packable_project_ids", return_value=list(tree_ids)), \
                    mock.patch.object(gate, "_tag_exists", return_value=tag_exists), \
                    mock.patch.object(gate, "_cut_commit", return_value="cut-commit"), \
                    contextlib.redirect_stdout(out):
                code = gate.remote_state_check(root, **({"tag_hint": hint} if hint else {}))
        return code, out.getvalue()

    @staticmethod
    def _state(published: int, missing=(), unreachable=()):
        remote_state = importlib.import_module("remote_state")
        return remote_state.ReleaseState("1.0.0-preview.3", tuple(missing), tuple(unreachable), published)

    def test_published_and_untagged_is_red_and_says_how_to_tag(self):
        code, text = self._check(self._state(2), hint=lambda version: f"RUN-THE-TAG-COMMAND {version}")

        self.assertEqual(code, 1)
        self.assertIn("❌ v1.0.0-preview.3 is on nuget.org (2/2 packages) but has no tag. RUN-THE-TAG-COMMAND 1.0.0-preview.3", text)

    def test_the_public_default_hint_names_no_private_tool(self):
        code, text = self._check(self._state(2))

        self.assertEqual(code, 1)
        self.assertIn("Push the tag v1.0.0-preview.3 on the commit its packages name", text)

    def test_a_half_published_cut_is_red_and_warns_against_a_new_run(self):
        code, text = self._check(self._state(1, missing=["B"]))

        self.assertEqual(code, 1)
        self.assertIn("run its failed job again", text)

    def test_nothing_on_nuget_yet_is_information_not_red(self):
        code, text = self._check(self._state(0, missing=["A", "B"]))

        self.assertEqual(code, 0)
        self.assertIn("ℹ️ v1.0.0-preview.3 is cut and waits to be published", text)

    def test_an_unreachable_nuget_only_warns(self):
        code, text = self._check(self._state(0, unreachable=["A", "B"]))

        self.assertEqual(code, 0)
        self.assertIn("⚠️ v1.0.0-preview.3 is cut and has no tag; nuget.org was not reachable", text)

    def test_the_package_set_of_a_cut_is_the_set_of_its_cut_commit_not_the_working_tree(self):
        """A project added after the cut is not part of it; counting it called a complete publish half done."""
        asked_for: list[list[str]] = []

        code, text = self._check(
            self._state(2), tree_ids=("A", "B", "C"), cut_ids=("A", "B"), asked_for=asked_for)

        self.assertEqual(asked_for, [["A", "B"]])
        self.assertEqual(code, 1)
        self.assertIn("(2/2 packages)", text)

    def test_a_cut_commit_that_git_cannot_read_falls_back_to_the_working_tree_and_says_so(self):
        asked_for: list[list[str]] = []

        code, text = self._check(
            self._state(2), tree_ids=("A", "B", "C"), cut_ids=None, asked_for=asked_for)

        self.assertEqual(asked_for, [["A", "B", "C"]])
        self.assertIn("could not be read; the package set came from the working tree", text)

    def test_the_cut_commit_is_the_one_that_first_wrote_the_dated_heading(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            env = {**os.environ, "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1"}

            def git(*args: str) -> str:
                return subprocess.run(
                    ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", *args],
                    cwd=root, env=env, check=True, capture_output=True, text=True).stdout.strip()

            git("init", "-q", "-b", "main")
            (root / "CHANGELOG.md").write_text("# Changelog\n\n## [Unreleased]\n\n- a\n", encoding="utf-8")
            git("add", "-A")
            git("commit", "-q", "-m", "before")
            (root / "CHANGELOG.md").write_text(
                "# Changelog\n\n## [Unreleased]\n\n## [1.0.0-preview.3] - 2026-10-01\n\n- a\n", encoding="utf-8")
            git("add", "-A")
            git("commit", "-q", "-m", "Cut 1.0.0-preview.3")
            cut = git("rev-parse", "HEAD")
            (root / "later.txt").write_text("x", encoding="utf-8")
            git("add", "-A")
            git("commit", "-q", "-m", "after")

            self.assertEqual(gate._cut_commit(root, "1.0.0-preview.3"), cut)
            self.assertIsNone(gate._cut_commit(root, "9.9.9"))

    def test_a_directory_without_git_has_no_cut_commit(self):
        with tempfile.TemporaryDirectory() as temp:
            self.assertIsNone(gate._cut_commit(pathlib.Path(temp), "1.0.0-preview.3"))

    def test_a_cut_that_has_its_tag_says_nothing_about_a_missing_one(self):
        code, text = self._check(self._state(2), tag_exists=True)

        self.assertEqual(code, 0)
        self.assertNotIn("has no tag", text)

    def test_a_tagged_last_release_is_not_a_pending_cut(self):
        code, text = self._check(self._state(2), changelog="# Changelog\n\n## [1.0.0-preview.2] - 2026-09-20\n- y\n")

        self.assertEqual(code, 0)
        self.assertNotIn("has no tag", text)

    def test_a_burned_tag_with_its_number_taken_over_by_the_fix_is_not_reported(self):
        """preview.3 burned and never reached nuget.org; preview.4 took over the heading. The baseline skips the
        burned tag, preview.4 is the cut, and only it is asked about."""
        changelog = ("# Changelog\n\n## [1.0.0-preview.4] - 2026-10-05\n- fix\n"
                     "## [1.0.0-preview.2] - 2026-09-20\n- y\n")
        code, text = self._check(self._state(0, missing=["A", "B"]), changelog=changelog)

        self.assertEqual(code, 0)
        self.assertIn("v1.0.0-preview.4 is cut and waits", text)
        self.assertNotIn("preview.3", text)

    def test_the_closing_run_hands_the_extension_hint_to_the_check(self):
        extension = dataclasses.replace(gate.PUBLIC, tag_hint=lambda version: f"hint for {version}")
        with mock.patch.object(gate, "remote_state_check", return_value=0) as check:
            gate.main(["remote-state"], extension=extension)

        self.assertEqual(check.call_args.kwargs["tag_hint"]("9"), "hint for 9")


if __name__ == "__main__":
    unittest.main()
