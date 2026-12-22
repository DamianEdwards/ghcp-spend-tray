#!/usr/bin/env python3
"""Re-run a failed workflow run whose macOS job never got a hosted runner.

Each retry re-runs only the lost job and its dependents, so genuine failures are never repeated. The loop waits for
every retry so the cap holds even if re-runs started with GITHUB_TOKEN don't trigger workflow_run again.
"""

import json
import os
import re
import subprocess
import sys
import time
from typing import NamedTuple
import urllib.parse

MAX_ATTEMPTS = 3
POLL_SECONDS = 60
WATCH_MINUTES = 80
PAGE_SIZE = 100
LOST_RUNNER_MESSAGE = "was not acquired by Runner"


class Trigger(NamedTuple):
    repo: str
    run_id: int
    attempt: int
    workflow_id: int
    branch: str
    head_repository: str


def say(message):
    print(message, flush=True)


def clean(value):
    # Job names come from workflow files, including fork pull requests; keep them from forging log commands.
    return re.sub(r"[\x00-\x1f\x7f]+", " ", str(value))


def gh_api(method, path, *, attempts=3, pause=5):
    # Always pass the method explicitly and put the query in the path: gh switches to POST when given -f/-F fields.
    for attempt in range(1, attempts + 1):
        try:
            output = subprocess.check_output(["gh", "api", "--method", method, path], text=True)
        except subprocess.CalledProcessError:
            # Only reads are repeated: a re-run request that failed may still have been accepted. One transient
            # error shouldn't end a watch that can last over an hour.
            if method != "GET" or attempt == attempts:
                raise
            time.sleep(pause)
        else:
            return json.loads(output) if output.strip() else None


def read_run(api, trigger):
    run = api("GET", f"repos/{trigger.repo}/actions/runs/{trigger.run_id}")
    return run["run_attempt"], run["status"], run.get("conclusion")


def newest_run_id(api, trigger):
    query = urllib.parse.urlencode({"branch": trigger.branch, "per_page": PAGE_SIZE})
    runs = api("GET", f"repos/{trigger.repo}/actions/workflows/{trigger.workflow_id}/runs?{query}")["workflow_runs"]
    mine = [run for run in runs if (run.get("head_repository") or {}).get("full_name") == trigger.head_repository]
    return max(mine, key=lambda run: run["run_number"])["id"] if mine else None


def lost_runner_jobs(api, trigger, attempt):
    base = f"repos/{trigger.repo}/actions/runs/{trigger.run_id}/attempts/{attempt}/jobs"
    jobs, page = [], 1
    while True:
        batch = api("GET", f"{base}?per_page={PAGE_SIZE}&page={page}")["jobs"]
        jobs += batch
        if len(batch) < PAGE_SIZE:
            break
        page += 1
    lost = []
    for job in jobs:
        labels = job.get("labels") or []
        if job.get("conclusion") != "cancelled" or not any(str(label).lower().startswith("macos") for label in labels):
            continue
        annotations = api("GET", f"repos/{trigger.repo}/check-runs/{job['id']}/annotations?per_page={PAGE_SIZE}")
        if any(item.get("annotation_level") == "failure" and LOST_RUNNER_MESSAGE in (item.get("message") or "")
               for item in annotations):
            lost.append(job)
    return lost


def rerun(api, trigger, lost):
    repo = f"repos/{trigger.repo}"
    if len(lost) == 1:
        try:
            api("POST", f"{repo}/actions/jobs/{lost[0]['id']}/rerun")
            return
        except subprocess.CalledProcessError:
            # Jobs inside reusable workflows may not accept a single-job re-run.
            say("::warning::Re-running only the lost job was rejected; re-running all failed jobs instead.")
    api("POST", f"{repo}/actions/runs/{trigger.run_id}/rerun-failed-jobs")


def retry(api, trigger, *, max_attempts=MAX_ATTEMPTS, poll_seconds=POLL_SECONDS, watch_seconds=WATCH_MINUTES * 60,
          sleep=time.sleep, clock=time.monotonic):
    run_id, attempt = trigger.run_id, trigger.attempt
    deadline = clock() + watch_seconds
    while True:
        current, status, conclusion = read_run(api, trigger)
        if current != attempt:
            say(f"::notice::Run {run_id} is already on attempt {current}; leaving attempt {attempt} alone.")
            return
        if status != "completed" or conclusion != "failure":
            say(f"Run {run_id} attempt {attempt} is {status} ({conclusion}); nothing to retry.")
            return

        # Re-running an older run would cancel a newer one through cancel-in-progress or revive a stale release.
        newest = newest_run_id(api, trigger)
        if newest is not None and newest != run_id:
            say(f"::notice::Run {newest} supersedes run {run_id}; not retrying.")
            return

        lost = lost_runner_jobs(api, trigger, attempt)
        if not lost:
            say(f"Run {run_id} attempt {attempt} didn't fail because of a lost macOS runner; nothing to retry.")
            return
        for job in lost:
            say(f"Job '{clean(job['name'])}' ({job['id']}) was cancelled because no macOS runner picked it up.")
        if attempt >= max_attempts:
            say(f"::warning::Run {run_id} lost a macOS runner on attempt {attempt}, the retry limit; "
                "re-run it manually.")
            return

        what = f"job {lost[0]['id']}" if len(lost) == 1 else "failed jobs"
        say(f"::notice::Re-running {what} of run {run_id} (attempt {attempt + 1} of {max_attempts}).")
        rerun(api, trigger, lost)
        attempt += 1
        if attempt >= max_attempts:
            return

        say(f"Waiting for run {run_id} attempt {attempt} to finish...")
        while True:
            sleep(poll_seconds)
            current, status, _ = read_run(api, trigger)
            if current > attempt or (current == attempt and status == "completed"):
                break
            if clock() >= deadline:
                say(f"::notice::Stopped waiting for run {run_id} attempt {attempt} after {watch_seconds // 60} "
                    "minutes (it may be waiting for approval); a later runner loss needs a manual re-run unless "
                    "its completion triggers this workflow again.")
                return


def main():
    try:
        branch, head_repository = os.environ.get("HEAD_BRANCH", ""), os.environ.get("HEAD_REPOSITORY", "")
        if not branch or not head_repository:
            say("::notice::The run has no head branch or repository to compare with newer runs; not retrying.")
            return 0
        trigger = Trigger(os.environ["GITHUB_REPOSITORY"], int(os.environ["RUN_ID"]), int(os.environ["RUN_ATTEMPT"]),
                          int(os.environ["WORKFLOW_ID"]), branch, head_repository)
        retry(gh_api, trigger)
    except (ValueError, KeyError, TypeError, OSError, subprocess.CalledProcessError) as error:
        say(f"::error::macOS runner retry failed: {clean(error)}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
