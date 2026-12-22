import contextlib
import io
import os
from pathlib import Path
import re
import subprocess
import unittest
from unittest import mock
import urllib.parse

import retry_macos_runner_loss as retry


ROOT = Path(__file__).resolve().parents[2]
REPO = "owner/repo"
LOST = "The job was not acquired by Runner of type hosted even after multiple attempts"
CAPACITY = "Due to capacity constraints, jobs targeting macOS arm64 runners may experience longer queue times."
BUILD, TEST_MACOS, PUBLISH_MACOS, TEST_UBUNTU, BUNDLE = range(5)
RERUN_FAILED = f"POST repos/{REPO}/actions/runs/42/rerun-failed-jobs"
TRIGGER = retry.Trigger(REPO, 42, 1, 7, "feature", REPO)


def job_id(attempt, kind):
    return attempt * 100 + kind


def rerun_job(attempt, kind=TEST_MACOS):
    return f"POST repos/{REPO}/actions/jobs/{job_id(attempt, kind)}/rerun"


class Clock:
    def __init__(self):
        self.now = 0

    def __call__(self):
        return self.now

    def sleep(self, seconds):
        self.now += seconds
        if self.now > 24 * 3600:
            raise AssertionError("The wait loop kept polling for a day.")


class FakeApi:
    """Answers like the GitHub REST API for run 42 (workflow 7, branch feature) of owner/repo.

    Shapes follow real responses for runs that lost a macOS runner, including the API's behaviour of listing
    runs from every branch unless a branch filter is sent.
    """

    def __init__(self, attempt=1, lost=(1,), polls=1, newer_run=False, second_mac_lost=False, ordinary_cancel=False,
                 reject_job_rerun=False, padding=0, job_name="test (macos-26)", lost_level="failure",
                 rerun_while_waiting=False):
        self.attempt, self.lost, self.polls, self.waiting = attempt, set(lost), polls, 0
        self.newer_run, self.second_mac_lost = newer_run, second_mac_lost
        self.ordinary_cancel, self.reject_job_rerun = ordinary_cancel, reject_job_rerun
        self.padding, self.job_name = padding, job_name
        self.lost_level, self.rerun_while_waiting = lost_level, rerun_while_waiting
        self.calls = []

    def __call__(self, method, path):
        self.calls.append(f"{method} {path}")
        url = urllib.parse.urlparse(path)
        query = urllib.parse.parse_qs(url.query)
        route = f"{method} {url.path}"
        prefix = f"repos/{REPO}/"
        if route == f"GET {prefix}actions/runs/42":
            return self.run_state()
        if route == f"GET {prefix}actions/workflows/7/runs":
            return self.workflow_runs(query)
        jobs = re.fullmatch(rf"GET {prefix}actions/runs/42/attempts/(\d+)/jobs", route)
        if jobs:
            return self.jobs(int(jobs[1]), query)
        annotations = re.fullmatch(rf"GET {prefix}check-runs/(\d+)/annotations", route)
        if annotations:
            return self.annotations(int(annotations[1]))
        job_rerun = re.fullmatch(rf"POST {prefix}actions/jobs/\d+/rerun", route)
        if job_rerun or route == RERUN_FAILED:
            if job_rerun and self.reject_job_rerun:
                raise subprocess.CalledProcessError(1, ["gh", "api", path])
            self.attempt += 1
            self.waiting = self.polls
            return None
        raise AssertionError(f"Unexpected gh call: {method} {path}")

    def run_state(self):
        if self.waiting:
            self.waiting -= 1
            if self.rerun_while_waiting:
                self.attempt, self.rerun_while_waiting = self.attempt + 1, False
            return dict(run_attempt=self.attempt, status="in_progress", conclusion=None)
        conclusion = "failure" if self.attempt in self.lost else "success"
        return dict(run_attempt=self.attempt, status="completed", conclusion=conclusion)

    def workflow_runs(self, query):
        runs = [(42, 10, REPO, "feature"), (99, 12, "fork/repo", "feature"), (98, 13, REPO, "other")]
        if self.newer_run:
            runs.append((43, 11, REPO, "feature"))
        branch = query.get("branch")
        found = [dict(id=run_id, run_number=number, head_branch=name, head_repository=dict(full_name=repository))
                 for run_id, number, repository, name in runs if branch is None or branch == [name]]
        return dict(total_count=len(found), workflow_runs=sorted(found, key=lambda run: -run["run_number"]))

    def jobs(self, attempt, query):
        lost = attempt in self.lost

        def job(kind, name, label, conclusion):
            cancelled = conclusion == "cancelled"
            return dict(id=job_id(attempt, kind), name=name, status="completed", conclusion=conclusion,
                        runner_id=0 if cancelled else 5, runner_name="" if cancelled else "GitHub Actions 5",
                        labels=[label] if label else [], steps=[] if cancelled else [dict(name="Set up job")])

        everything = [dict(id=9000 + index, name=f"filler {index}", conclusion="success", labels=["ubuntu-24.04"])
                      for index in range(self.padding)]
        everything += [
            job(BUILD, "build", "ubuntu-24.04", "success"),
            job(TEST_MACOS, self.job_name, "macos-26", "cancelled" if lost else "success"),
            job(PUBLISH_MACOS, "publish-macos", "macos-26", "cancelled" if lost and self.second_mac_lost else "success"),
            job(TEST_UBUNTU, "test (ubuntu-24.04)", "ubuntu-24.04", "cancelled"),
            job(BUNDLE, "bundle", None, "skipped"),
        ]
        page, size = int(query.get("page", ["1"])[0]), int(query["per_page"][0])
        return dict(total_count=len(everything), jobs=everything[(page - 1) * size:page * size])

    def annotations(self, job):
        if self.ordinary_cancel and job % 100 in (TEST_MACOS, PUBLISH_MACOS):
            return [dict(annotation_level="failure", message="The operation was canceled.")]
        return [dict(annotation_level=self.lost_level, message=LOST), dict(annotation_level="notice", message=CAPACITY)]


def posts(api):
    return [call for call in api.calls if call.startswith("POST ")]


def run_retry(api, attempt=1, **options):
    clock = Clock()
    options.setdefault("poll_seconds", 0)
    output = io.StringIO()
    with contextlib.redirect_stdout(output):
        retry.retry(api, TRIGGER._replace(attempt=attempt), sleep=clock.sleep, clock=clock, **options)
    return output.getvalue()


class RetryTests(unittest.TestCase):
    def test_retries_only_the_lost_job_and_waits_for_the_result(self):
        api = FakeApi()
        output = run_retry(api)
        self.assertEqual(posts(api), [rerun_job(1)])
        self.assertIn("Waiting for run 42 attempt 2", output)
        self.assertEqual(api.attempt, 2)

    def test_stops_after_two_retries_without_waiting_for_the_last(self):
        api = FakeApi(lost=(1, 2))
        run_retry(api)
        self.assertEqual(posts(api), [rerun_job(1), rerun_job(2)])
        self.assertEqual(api.calls[-1], rerun_job(2))
        self.assertEqual(api.attempt, 3)

    def test_leaves_a_run_at_the_retry_limit_alone(self):
        api = FakeApi(attempt=3, lost=(3,))
        output = run_retry(api, attempt=3)
        self.assertEqual(posts(api), [])
        self.assertIn("retry limit", output)

    def test_ignores_ordinary_cancellations_and_lost_non_macos_runners(self):
        api = FakeApi(ordinary_cancel=True)
        output = run_retry(api)
        self.assertEqual(posts(api), [])
        self.assertIn("didn't fail because of a lost macOS runner", output)

    def test_only_failure_annotations_count_as_a_lost_runner(self):
        api = FakeApi(lost_level="notice")
        output = run_retry(api)
        self.assertEqual(posts(api), [])
        self.assertIn("didn't fail because of a lost macOS runner", output)

    def test_ignores_runs_that_are_running_or_succeeded(self):
        running = FakeApi()
        running.waiting = 1
        for api in (running, FakeApi(lost=())):
            with self.subTest(calls=api.calls):
                self.assertIn("nothing to retry", run_retry(api))
                self.assertEqual(posts(api), [])

    def test_skips_runs_superseded_by_a_newer_run_on_the_same_branch(self):
        api = FakeApi(newer_run=True)
        output = run_retry(api)
        self.assertEqual(posts(api), [])
        self.assertIn("Run 43 supersedes run 42", output)

    def test_leaves_a_run_that_was_already_rerun_alone(self):
        api = FakeApi(attempt=2, lost=(1, 2))
        output = run_retry(api, attempt=1)
        self.assertEqual(posts(api), [])
        self.assertIn("already on attempt 2", output)

    def test_reruns_failed_jobs_when_several_macos_jobs_were_lost(self):
        api = FakeApi(second_mac_lost=True)
        run_retry(api)
        self.assertEqual(posts(api), [RERUN_FAILED])

    def test_falls_back_to_failed_jobs_when_the_job_rerun_is_rejected(self):
        api = FakeApi(reject_job_rerun=True)
        output = run_retry(api)
        self.assertEqual(posts(api), [rerun_job(1), RERUN_FAILED])
        self.assertIn("rejected", output)

    def test_stops_waiting_at_the_watch_deadline(self):
        api = FakeApi(polls=float("inf"))
        output = run_retry(api, poll_seconds=60, watch_seconds=120)
        self.assertEqual(posts(api), [rerun_job(1)])
        self.assertIn("Stopped waiting for run 42 attempt 2 after 2 minutes", output)

    def test_stops_waiting_when_someone_else_reruns_the_run(self):
        api = FakeApi(rerun_while_waiting=True)
        output = run_retry(api, poll_seconds=60, watch_seconds=3600)
        self.assertEqual(posts(api), [rerun_job(1)])
        self.assertIn("already on attempt 3", output)

    def test_finds_lost_jobs_beyond_the_first_page(self):
        api = FakeApi(padding=retry.PAGE_SIZE)
        run_retry(api)
        self.assertEqual(posts(api), [rerun_job(1)])
        self.assertTrue(any("attempts/1/jobs?per_page=100&page=2" in call for call in api.calls))

    def test_job_names_cannot_forge_workflow_commands(self):
        api = FakeApi(job_name="test (macos-26)\n::error::forged")
        output = run_retry(api)
        self.assertNotIn("\n::error::forged", output)
        self.assertIn("test (macos-26) ::error::forged", output)


class MainTests(unittest.TestCase):
    # Attempt 2 makes the retry the last one, so the run never waits for a re-run to finish.
    ENVIRONMENT = dict(GITHUB_REPOSITORY=REPO, RUN_ID="42", RUN_ATTEMPT="2", WORKFLOW_ID="7", HEAD_BRANCH="feature",
                       HEAD_REPOSITORY=REPO)

    def run_main(self, api, **overrides):
        environment = {key: value for key, value in {**self.ENVIRONMENT, **overrides}.items() if value is not None}
        output = io.StringIO()
        with mock.patch.dict(os.environ, environment, clear=True), mock.patch.object(retry, "gh_api", api), \
                contextlib.redirect_stdout(output):
            return retry.main(), output.getvalue()

    def test_reads_the_run_from_the_workflow_environment(self):
        api = FakeApi(attempt=2, lost=(2,))
        code, _ = self.run_main(api)
        self.assertEqual(code, 0)
        self.assertEqual(posts(api), [rerun_job(2)])

    def test_skips_runs_without_a_head_branch(self):
        api = FakeApi()
        code, output = self.run_main(api, HEAD_BRANCH="")
        self.assertEqual((code, api.calls), (0, []))
        self.assertIn("not retrying", output)

    def test_reports_api_and_input_failures_as_errors(self):
        def failing(method, path):
            raise subprocess.CalledProcessError(1, ["gh", "api", path])

        for api, overrides in ((failing, {}), (FakeApi(), {"RUN_ID": None}), (FakeApi(), {"RUN_ATTEMPT": "one"})):
            with self.subTest(overrides=overrides):
                code, output = self.run_main(api, **overrides)
                self.assertEqual(code, 1)
                self.assertIn("::error::macOS runner retry failed", output)


class GhApiTests(unittest.TestCase):
    def test_passes_an_explicit_method_and_never_fields(self):
        with mock.patch.object(retry.subprocess, "check_output", return_value='{"run_attempt": 2}') as call:
            self.assertEqual(retry.gh_api("GET", "repos/owner/repo/actions/runs/42?per_page=100"), {"run_attempt": 2})
        call.assert_called_once_with(["gh", "api", "--method", "GET", "repos/owner/repo/actions/runs/42?per_page=100"],
                                     text=True)

    def test_accepts_an_empty_response(self):
        with mock.patch.object(retry.subprocess, "check_output", return_value=""):
            self.assertIsNone(retry.gh_api("POST", "repos/owner/repo/actions/jobs/1/rerun"))

    def test_retries_reads_that_fail_transiently(self):
        failure = subprocess.CalledProcessError(1, ["gh"])
        with mock.patch.object(retry.subprocess, "check_output", side_effect=[failure, failure, '{"run_attempt": 2}']) \
                as call, mock.patch.object(retry.time, "sleep") as sleep:
            self.assertEqual(retry.gh_api("GET", "repos/owner/repo/actions/runs/42"), {"run_attempt": 2})
        self.assertEqual((call.call_count, sleep.call_count), (3, 2))

    def test_gives_up_on_a_read_that_keeps_failing(self):
        failure = subprocess.CalledProcessError(1, ["gh"])
        with mock.patch.object(retry.subprocess, "check_output", side_effect=failure) as call, \
                mock.patch.object(retry.time, "sleep"):
            with self.assertRaises(subprocess.CalledProcessError):
                retry.gh_api("GET", "repos/owner/repo/actions/runs/42")
        self.assertEqual(call.call_count, 3)

    def test_never_repeats_a_write(self):
        failure = subprocess.CalledProcessError(1, ["gh"])
        with mock.patch.object(retry.subprocess, "check_output", side_effect=failure) as call, \
                mock.patch.object(retry.time, "sleep") as sleep:
            with self.assertRaises(subprocess.CalledProcessError):
                retry.gh_api("POST", "repos/owner/repo/actions/jobs/1/rerun")
        self.assertEqual((call.call_count, sleep.call_count), (1, 0))


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflows = ROOT / ".github/workflows"
        cls.workflow = (cls.workflows / "macos-runner-retry.yml").read_text(encoding="utf-8")

    def test_watches_every_workflow_that_uses_a_macos_runner(self):
        expected = []
        for path in sorted(self.workflows.glob("*.yml")):
            text = path.read_text(encoding="utf-8")
            if path.name != "macos-runner-retry.yml" and re.search(
                    r"^\s*(?:-\s+)?(?:runs-on|runner):\s*['\"]?macos-", text, re.MULTILINE):
                expected.append(re.search(r"^name: (.+)$", text, re.MULTILINE).group(1).strip())
        watched = re.search(r"^    workflows:\n((?:      - .+\n)+)", self.workflow, re.MULTILINE).group(1)
        self.assertTrue(expected)
        self.assertEqual(sorted(re.findall(r"- (.+)", watched)), sorted(expected))

    def test_runs_only_after_a_completed_failed_run_below_the_cap(self):
        triggers = re.search(r"^on:\n(.*?)\npermissions:", self.workflow, re.MULTILINE | re.DOTALL).group(1)
        self.assertEqual(re.findall(r"^  ([a-z_]+):", triggers, re.MULTILINE), ["workflow_run"])
        self.assertIn("types: [completed]", triggers)
        condition = re.search(r"^    if: (.+)$", self.workflow, re.MULTILINE).group(1)
        self.assertIn("github.event.workflow_run.conclusion == 'failure'", condition)
        self.assertEqual(re.findall(r"run_attempt < (\d+)", condition), [str(retry.MAX_ATTEMPTS)])

    def test_token_permissions_are_minimal(self):
        self.assertRegex(self.workflow, r"(?m)^permissions: \{\}$")
        block = re.search(r"^    permissions:\n((?:      \w+: \w+\n)+)", self.workflow, re.MULTILINE).group(1)
        self.assertEqual(dict(re.findall(r"(\w+): (\w+)", block)),
                         dict(actions="write", checks="read", contents="read"))

    def test_never_checks_out_or_runs_code_from_the_retried_run(self):
        actions = re.findall(r"uses: (\S+)", self.workflow)
        self.assertEqual(len(actions), 1)
        self.assertRegex(actions[0], r"^actions/checkout@[0-9a-f]{40}$")
        self.assertIn("persist-credentials: false", self.workflow)
        self.assertNotRegex(self.workflow, r"(?m)^\s+(?:ref|repository|token):")
        self.assertEqual(re.findall(r"(?m)^\s+run: (.+)$", self.workflow), ["python3 tools/ci/retry_macos_runner_loss.py"])

    def test_provides_the_inputs_the_script_reads_from_the_workflow_run_event(self):
        environment = dict(re.findall(r"(?m)^          (\w+): (.+)$", self.workflow))
        self.assertEqual(environment.pop("GH_TOKEN"), "${{ github.token }}")
        self.assertEqual(set(environment), {"RUN_ID", "RUN_ATTEMPT", "WORKFLOW_ID", "HEAD_BRANCH", "HEAD_REPOSITORY"})
        for value in environment.values():
            self.assertRegex(value, r"^\$\{\{ github\.event\.workflow_run\.[a-z_.]+ \}\}$")

    def test_serialises_retries_per_run_and_outlasts_the_watch_deadline(self):
        self.assertIn("group: macos-runner-retry-${{ github.event.workflow_run.id }}", self.workflow)
        self.assertIn("cancel-in-progress: false", self.workflow)
        timeout = int(re.search(r"timeout-minutes: (\d+)", self.workflow).group(1))
        self.assertGreater(timeout, retry.WATCH_MINUTES)


if __name__ == "__main__":
    unittest.main()
