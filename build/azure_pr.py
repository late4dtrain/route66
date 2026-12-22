"""Validate PR evidence from GitHub for the trusted main-branch Azure coordinator."""

import argparse
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path


WORKFLOW = "component-tests.yml"
WORKFLOW_PATH = ".github/workflows/" + WORKFLOW
CONTEXT = "Route66 / Azure integration"


class Ineligible(Exception):
    """A policy rejection, with a fixed message safe to include in a workflow log."""


def require(condition, reason):
    if not condition:
        raise Ineligible(reason)


def number(value):
    if not re.fullmatch(r"[1-9][0-9]{0,19}", str(value)):
        raise ValueError("Invalid GitHub ID")
    return int(value)


def sha(value):
    if not re.fullmatch(r"[a-f0-9]{40}", value):
        raise ValueError("Invalid commit SHA")
    return value


def api(path, *, pages=False, **fields):
    command = ["gh", "api", "--method", "POST" if fields else "GET",
               f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}"]
    if pages:
        command.extend(["--paginate", "--slurp"])
    for name, value in fields.items():
        command.extend(["-f", f"{name}={value}"])
    result = subprocess.run(command, check=True, capture_output=True, timeout=60)
    data = json.loads(result.stdout)
    return [item for page in data for item in page] if pages else data


@dataclass(frozen=True)
class Candidate:
    pr_number: int
    head_sha: str
    base_sha: str
    candidate_sha: str

    @classmethod
    def expected(cls):
        return cls(number(os.environ["PR_NUMBER"]), sha(os.environ["HEAD_SHA"]),
                   sha(os.environ["BASE_SHA"]), sha(os.environ["CANDIDATE_SHA"]))

    @property
    def description(self):
        return f"PR {self.pr_number} base {self.base_sha} merge {self.candidate_sha}"


def event():
    require(os.environ["GITHUB_EVENT_NAME"] == "workflow_run" and os.environ["GITHUB_REF"] == "refs/heads/main"
            and os.environ["GITHUB_RUN_ATTEMPT"] == "1",
            "Use a new Component tests completion on main. Coordinator reruns cannot provision.")
    payload = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
    require(payload["action"] == "completed" and payload["repository"]["id"] == number(os.environ["GITHUB_REPOSITORY_ID"])
            and payload["repository"]["full_name"].lower() == os.environ["GITHUB_REPOSITORY"].lower(),
            "The completion event does not match this repository.")
    return payload["workflow_run"]


def trusted(user, maintainers):
    return user["type"] == "User" and user["login"].lower() in maintainers


def run_link(run, workflow_id, maintainers):
    repo = number(os.environ["GITHUB_REPOSITORY_ID"])
    require(run["workflow_id"] == workflow_id and run["path"].partition("@")[0] == WORKFLOW_PATH
            and run["event"] == "pull_request" and run["status"] == "completed" and run["conclusion"] == "success"
            and run["repository"]["id"] == repo and run["head_repository"]["id"] == repo,
            "Expected successful same-repository Component tests on a pull request.")
    require(trusted(run["actor"], maintainers) and trusted(run["triggering_actor"], maintainers),
            "The component actor or rerun initiator is outside the maintainer policy.")
    links = run["pull_requests"]
    require(len(links) == 1, "Expected exactly one linked PR.")
    link = links[0]
    require(link["base"]["repo"]["id"] == repo == link["head"]["repo"]["id"] and link["base"]["ref"] == "main"
            and link["base"]["sha"] == sha(os.environ["GITHUB_SHA"]),
            "The linked PR is a fork or its base differs from trusted main.")
    return number(link["number"]), number(link["id"]), sha(link["head"]["sha"])


def check_latest(trigger, candidate, workflow_id, maintainers):
    # A PR workflow tests the synthetic merge. Compare both possible run identifiers and
    # never filter out queued, failed or cancelled runs when choosing the latest attempt.
    runs = []
    for commit in (candidate.head_sha, candidate.candidate_sha):
        result = api(f"actions/workflows/{WORKFLOW}/runs?event=pull_request&head_sha={commit}&per_page=100")
        require(len(result["workflow_runs"]) == result["total_count"], "Incomplete Component tests history.")
        for run in result["workflow_runs"]:
            require(run["head_sha"] == commit and run["event"] == "pull_request" and run["workflow_id"] == workflow_id,
                    "Unexpected Component tests history.")
            require(trusted(run["actor"], maintainers), "An earlier run for this revision has an untrusted actor.")
            runs.append(run)
    require(runs, "Missing Component tests history.")
    latest = max(number(run["run_number"]) for run in runs)
    matches = [run for run in runs if run["run_number"] == latest]
    require(len(matches) == 1, "Ambiguous Component tests history.")
    current = matches[0]
    require(all(number(trigger[key]) == number(current[key]) for key in ("id", "run_number", "run_attempt"))
            and current["head_sha"] == trigger["head_sha"]
            and all(current[field]["login"] == trigger[field]["login"] for field in ("actor", "triggering_actor"))
            and run_link(current, workflow_id, maintainers) == run_link(trigger, workflow_id, maintainers),
            "The event no longer identifies the latest successful Component tests attempt.")
    attempt = number(current["run_attempt"])
    run_id = number(current["id"])
    result = api(f"actions/runs/{run_id}/attempts/{attempt}/jobs?per_page=100")
    jobs = result["jobs"]
    required = {"test", "Containers (full)", "Containers (azure-sql)"}
    require(len(jobs) == result["total_count"] and all(
        job["run_id"] == run_id and job["run_attempt"] == attempt and job["head_sha"] == current["head_sha"]
        and job["status"] == "completed" for job in jobs), "Invalid job evidence for the exact attempt.")
    for name in required:
        selected = [job for job in jobs if job["name"] == name]
        require(len(selected) == 1 and selected[0]["conclusion"] == "success",
                "Missing, skipped, ambiguous or unsuccessful component or container test job.")


def sensitive(path):
    # Treat unknown build inputs as sensitive, including new scripts and project formats.
    return not (path == "README.md" or path.startswith(("docs/", "plan/")) and path.endswith(".md")
                or path.startswith(("src/", "demo/")) and path.endswith(".cs"))


def check_review(pr, candidate, maintainers):
    files = api(f"pulls/{candidate.pr_number}/files?per_page=100", pages=True)
    names = {item["filename"] for item in files}
    require(len(names) == len(files) == number(pr["changed_files"]), "Incomplete PR file list.")
    names.update(item["previous_filename"] for item in files
                 if item.get("status") == "renamed" or "previous_filename" in item)
    if not any(sensitive(path) for path in names):
        return

    # GitHub returns reviews in chronological order. Comments do not cancel a decision.
    decisions = {}
    for review in api(f"pulls/{candidate.pr_number}/reviews?per_page=100", pages=True):
        if trusted(review["user"], maintainers) and review["state"] in ("APPROVED", "CHANGES_REQUESTED", "DISMISSED"):
            decisions[review["user"]["login"].lower()] = review
    require(not any(review["state"] == "CHANGES_REQUESTED" for review in decisions.values())
            and any(review["state"] == "APPROVED" and review["commit_id"] == candidate.head_sha
                    for review in decisions.values()),
            "Sensitive changes need independent maintainer approval on this head, then a Component tests rerun.")


def pr_snapshot(pr_number):
    # File lists and reviews are queried by PR number, which can move during pagination.
    pr = api(f"pulls/{pr_number}")
    snapshot = {key: pr[key] for key in ("number", "id", "state", "draft", "mergeable", "merge_commit_sha",
                                          "changed_files", "user")}
    for branch in ("head", "base"):
        snapshot[branch] = {"sha": pr[branch]["sha"], "repo_id": pr[branch]["repo"]["id"]}
    snapshot["base"]["ref"] = pr["base"]["ref"]
    return snapshot


def resolve(trigger, *, failure_only=False):
    # Reporting a failure on a verified current same-repository PR does not
    # authorize a deployment. It must also work before an allowlist exists.
    maintainers = ({trigger[key]["login"].lower() for key in ("actor", "triggering_actor")}
                   if failure_only else
                   {name.strip().lower() for name in os.environ["ROUTE66_AZURE_MAINTAINERS"].split(",")})
    require(all(re.fullmatch("[a-z0-9][a-z0-9-]{0,38}", name) for name in maintainers),
            "Configure a comma-separated maintainer login allowlist before enabling live checks.")
    workflow = api(f"actions/workflows/{WORKFLOW}")
    require(workflow["state"] == "active" and workflow["path"] == WORKFLOW_PATH, "Component tests is not active.")
    workflow_id = number(workflow["id"])
    pr_number, pr_id, head = run_link(trigger, workflow_id, maintainers)
    pr = pr_snapshot(pr_number)
    repo = number(os.environ["GITHUB_REPOSITORY_ID"])
    require(pr["number"] == pr_number and pr["id"] == pr_id and pr["state"] == "open"
            and pr["draft"] is False and pr["mergeable"] is True and (failure_only or trusted(pr["user"], maintainers))
            and pr["head"]["repo_id"] == repo == pr["base"]["repo_id"] and pr["base"]["ref"] == "main"
            and pr["base"]["sha"] == os.environ["GITHUB_SHA"] and pr["head"]["sha"] == head,
            "Expected a current, open, mergeable, non-draft maintainer PR to main.")
    candidate = Candidate(pr_number, head, pr["base"]["sha"], sha(pr["merge_commit_sha"]))
    merge = api(f"git/commits/{candidate.candidate_sha}")
    require(merge["sha"] == candidate.candidate_sha
            and [parent["sha"] for parent in merge["parents"]] == [candidate.base_sha, head],
            "Merge parents differ from the selected base and head.")
    check_latest(trigger, candidate, workflow_id, maintainers)
    reviewers = maintainers - {pr["user"]["login"].lower(), trigger["actor"]["login"].lower()}
    if not failure_only:
        check_review(pr, candidate, reviewers)
    require(pr_snapshot(pr_number) == pr, "The PR changed during the eligibility check.")
    require(api("git/ref/heads/main")["object"]["sha"] == candidate.base_sha, "Main moved after Component tests.")
    return candidate


def run_url():
    return f"https://github.com/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{number(os.environ['GITHUB_RUN_ID'])}"


def current_status(candidate):
    # The combined endpoint returns only the most recent status for each context.
    result = api(f"commits/{candidate.head_sha}/status?per_page=100")
    require(result["sha"] == candidate.head_sha and len(result["statuses"]) == result["total_count"],
            "Incomplete commit status evidence.")
    matches = [s for s in result["statuses"] if s["context"].lower() == CONTEXT.lower()]
    require(len(matches) <= 1, "Ambiguous Azure status.")
    return matches[0] if matches else None


def new_attempt(trigger, status):
    # Older green evidence cannot cover a new Component tests attempt. GitHub
    # emits both timestamps as UTC seconds. Missing or ambiguous data fails closed.
    started, finished = trigger.get("run_started_at", ""), status.get("created_at", "")
    return all(re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", stamp)
               for stamp in (started, finished)) and started > finished


def check_available(candidate, trigger):
    status = current_status(candidate)
    if status and status["description"] == candidate.description:
        require(status["state"] != "success" or new_attempt(trigger, status),
                "This candidate has already passed Azure integration.")
        if status["state"] == "pending":
            # A cancelled coordinator might not have reached its final status job.
            prefix = f"https://github.com/{os.environ['GITHUB_REPOSITORY']}/actions/runs/"
            require(status["target_url"].startswith(prefix), "Unknown pending coordinator.")
            owner = number(status["target_url"][len(prefix):])
            require(api(f"actions/runs/{owner}")["status"] == "completed", "This candidate is already running.")


def check_pending(candidate):
    current = current_status(candidate)
    require(current and current["state"] == "pending" and current["target_url"] == run_url()
            and current["description"] == candidate.description,
            "This coordinator no longer owns the pending Azure check.")


def post_status(candidate, state):
    api(f"statuses/{candidate.head_sha}", state=state, context=CONTEXT, target_url=run_url(),
        description=candidate.description)


def execute(args):
    trigger = event()
    if args.command == "blocked":
        candidate = resolve(trigger, failure_only=True)
        check_available(candidate, trigger)
        post_status(candidate, "failure")
        return
    if args.command == "select":
        candidate = resolve(trigger)
        check_available(candidate, trigger)
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            for name, value in vars(candidate).items():
                print(f"{name}={value}", file=output)
            print("eligible=true", file=output)
        return

    candidate = Candidate.expected()
    links = trigger["pull_requests"]
    require(len(links) == 1 and links[0]["number"] == candidate.pr_number
            and links[0]["head"]["sha"] == candidate.head_sha and links[0]["base"]["sha"] == candidate.base_sha
            and candidate.base_sha == os.environ["GITHUB_SHA"],
            "The selected PR differs from this completion event.")
    if args.command == "recheck" or args.state == "success":
        require(resolve(trigger) == candidate, "The tested merge candidate has changed.")
    if args.command == "status" and args.state == "pending":
        current = current_status(candidate)
        require(not current or current["description"] != candidate.description or current["state"] != "success"
                or new_attempt(trigger, current),
                "This candidate has already passed Azure integration.")
    else:
        check_pending(candidate)
    if args.command == "status":
        post_status(candidate, args.state)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("select")
    commands.add_parser("blocked")
    commands.add_parser("recheck")
    commands.add_parser("status").add_argument("state", choices=("pending", "success", "failure"))
    args = parser.parse_args(argv)
    try:
        execute(args)
    except Ineligible as error:
        if args.command == "select":
            print(f"::notice::{error}")
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                print("eligible=false", file=output)
            return 0
        print(f"::error::{error}")
    except (OSError, subprocess.SubprocessError, KeyError, ValueError, TypeError, AttributeError):
        print("::error::Unable to verify GitHub PR evidence or record the Azure status.")
    else:
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main())
