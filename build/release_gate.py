"""Check the exact PR evidence for a merge or release, without downloading artifacts."""

import argparse
import os
import subprocess
import sys
from datetime import datetime

from azure_pr import CONTEXT, Candidate, api, number, sha


COMPONENTS = "component-tests.yml"
TERRAFORM = "terraform-azure-plan.yml"
AZURE = "azure-pr-tests.yml"


class GateError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise GateError(message)


def git(*refs):
    return subprocess.run(["git", "rev-parse", *refs], check=True, capture_output=True,
                          text=True, timeout=60).stdout.splitlines()


def timestamp(value):
    date = datetime.fromisoformat(value)
    require(date.tzinfo is not None, "Expected an offset-aware GitHub timestamp.")
    return date


def repo_id():
    return number(os.environ["GITHUB_REPOSITORY_ID"])


def completed(item):
    return item["status"] == "completed" and item["conclusion"] == "success"


def check_branch(link, candidate):
    return (link["number"] == candidate.pr_number and link["base"]["ref"] == "main"
            and link["head"]["repo"]["id"] == repo_id() == link["base"]["repo"]["id"]
            and link["base"]["sha"] == candidate.base_sha and link["head"]["sha"] == candidate.head_sha)


def check_run(run, workflow, required, cutoff):
    path = f".github/workflows/{workflow}"
    expected = api(f"actions/workflows/{workflow}")
    require(expected["state"] == "active" and expected["path"] == path
            and run["workflow_id"] == number(expected["id"]) and run["path"].partition("@")[0] == path
            and run["head_repository"]["id"] == repo_id() == run["repository"]["id"]
            and completed(run) and (cutoff is None or timestamp(run["updated_at"]) <= cutoff),
            f"Missing timely successful {workflow} run from this repository.")

    run_id, attempt = number(run["id"]), number(run["run_attempt"])
    result = api(f"actions/runs/{run_id}/attempts/{attempt}/jobs?per_page=100")
    jobs = result["jobs"]
    require(len(jobs) == result["total_count"] and all(
        job["run_id"] == run_id and job["run_attempt"] == attempt and job["head_sha"] == run["head_sha"]
        and job["status"] == "completed" and job["conclusion"] in ("success", "skipped") for job in jobs),
        f"Invalid or incomplete {workflow} job evidence.")
    for name in required:
        matches = [job for job in jobs if job["name"] == name]
        require(len(matches) == 1 and completed(matches[0]),
                f"Missing, skipped or unsuccessful required {workflow} job.")
    return {job["name"]: job for job in jobs}


def latest_pr_run(workflow, candidate, cutoff):
    runs = []
    for commit in (candidate.head_sha, candidate.candidate_sha):
        result = api(f"actions/workflows/{workflow}/runs?event=pull_request&head_sha={commit}&per_page=100")
        require(len(result["workflow_runs"]) == result["total_count"]
                and all(run["event"] == "pull_request" and run["head_sha"] == commit
                        for run in result["workflow_runs"]), f"Incomplete {workflow} history.")
        runs.extend(result["workflow_runs"])

    # Choose the newest run before checking its conclusion. An older passing
    # attempt can never replace a pending, cancelled or failed current one.
    require(runs, f"No {workflow} run for this revision.")
    latest = max(number(run["run_number"]) for run in runs)
    matches = [run for run in runs if run["run_number"] == latest]
    require(len(matches) == 1, f"Ambiguous {workflow} history.")
    run = matches[0]
    links = run["pull_requests"]
    # GitHub may clear the PR links after merge. In that case the trusted
    # coordinator's job name and the tested Git tree bind the evidence below.
    require((cutoff is not None and links == []) or (len(links) == 1 and check_branch(links[0], candidate)),
            f"Unexpected {workflow} PR or revision.")
    jobs = {"validate", "Azure prerequisites"} if workflow == TERRAFORM else {"test", "Containers (full)", "Containers (azure-sql)"}
    check_run(run, workflow, jobs, cutoff)
    return run


def live_status(head):
    # GitHub returns statuses newest first. Require the trusted pending/success
    # pair, including provenance which is absent on the combined endpoint.
    rows = api(f"commits/{sha(head)}/statuses?per_page=100")
    relevant = [s for s in rows if s["context"].lower() == CONTEXT.lower()][:2]
    require(len(relevant) == 2 and [s["state"] for s in relevant] == ["success", "pending"]
            and all(s["creator"]["login"] == "github-actions[bot]" and s["creator"]["type"] == "Bot"
                    and s["context"] == CONTEXT and s["target_url"] == relevant[0]["target_url"]
                    and s["description"] == relevant[0]["description"] for s in relevant),
            "Missing trusted Azure integration success and preceding pending status.")
    return relevant


def check_live(candidate, statuses, component, cutoff):
    success, pending = statuses
    prefix = f"https://github.com/{os.environ['GITHUB_REPOSITORY']}/actions/runs/"
    require(success["description"] == candidate.description and success["target_url"].startswith(prefix),
            "The live Azure status does not cover this PR merge candidate.")
    run_id = number(success["target_url"][len(prefix):])
    run = api(f"actions/runs/{run_id}")
    require(run["id"] == run_id and run["run_attempt"] == 1 and run["event"] == "workflow_run"
            and run["head_branch"] == "main" and run["head_sha"] == candidate.base_sha,
            "The Azure coordinator did not run from the trusted PR base on main.")

    # A status URL alone can point at another successful run. The report name
    # comes from the trusted workflow and includes its triggering test attempt.
    report = (f"report PR {candidate.pr_number} head {candidate.head_sha} merge {candidate.candidate_sha} "
              f"tests {number(component['id'])}.{number(component['run_attempt'])}")
    jobs = check_run(run, AZURE, {"select", "pending", "test / validate", "test / provision / terraform",
                                  "test / live", "test / cleanup / terraform", "test / purge",
                                  "test / result", report}, cutoff)
    require(timestamp(component["updated_at"]) <= timestamp(pending["created_at"]) <= timestamp(success["created_at"])
            <= timestamp(run["updated_at"]), "Unexpected Azure status ordering.")
    for job, status in ((jobs["pending"], pending), (jobs[report], success)):
        require(timestamp(job["started_at"]) <= timestamp(status["created_at"]) <= timestamp(job["completed_at"]),
                "The Azure status was posted outside its trusted coordinator job.")


def check_evidence(pr, candidate, statuses, merged=None):
    require(check_branch(pr, candidate) and pr["draft"] is False, "Expected a same-repository PR into main.")
    tested = api(f"git/commits/{candidate.candidate_sha}")
    require(tested["sha"] == candidate.candidate_sha
            and [p["sha"] for p in tested["parents"]] == [candidate.base_sha, candidate.head_sha],
            "The tested merge did not combine the exact PR head and trusted main base.")
    cutoff = None
    if merged is not None:
        cutoff = timestamp(pr["merged_at"])
        require(merged["sha"] == pr["merge_commit_sha"]
                and [p["sha"] for p in merged["parents"]] in ([candidate.base_sha],
                                                              [candidate.base_sha, candidate.head_sha])
                and sha(merged["tree"]["sha"]) == tested["tree"]["sha"],
                "The tagged commit does not contain the tested tree on the same base.")
    component = latest_pr_run(COMPONENTS, candidate, cutoff)
    latest_pr_run(TERRAFORM, candidate, cutoff)
    check_live(candidate, statuses, component, cutoff)
    require(live_status(candidate.head_sha) == statuses, "Azure status changed during verification.")


def check_pr(pr_number):
    """Run from the trusted main checkout immediately before a guarded merge."""
    path = f"pulls/{number(pr_number)}"
    pr = api(path)
    candidate = Candidate(pr_number, sha(pr["head"]["sha"]), sha(pr["base"]["sha"]), sha(pr["merge_commit_sha"]))
    require(git("HEAD") == [candidate.base_sha] and pr["state"] == "open" and pr["mergeable"] is True
            and pr["merged_at"] is None, "Expected a mergeable open PR and its exact trusted base checkout.")
    check_evidence(pr, candidate, live_status(candidate.head_sha))
    current = api(path)
    require(check_branch(current, candidate) and current["state"] == "open" and current["mergeable"] is True
            and current["draft"] is False and current["merge_commit_sha"] == candidate.candidate_sha
            and api("git/ref/heads/main")["object"]["sha"] == candidate.base_sha,
            "The PR or main changed during verification.")
    return candidate


def check_main(commit):
    result = api(f"actions/workflows/{COMPONENTS}/runs?event=push&branch=main&head_sha={commit}&per_page=100")
    runs = result["workflow_runs"]
    require(runs and len(runs) == result["total_count"] and all(
        run["event"] == "push" and run["head_branch"] == "main" and run["head_sha"] == commit for run in runs),
        "Missing or incomplete main push evidence for the tagged commit.")
    latest = max(number(run["run_number"]) for run in runs)
    matches = [run for run in runs if run["run_number"] == latest]
    require(len(matches) == 1, "Ambiguous main push evidence.")
    # Container jobs are PR-only. The merged tree has its own required component run.
    check_run(matches[0], COMPONENTS, {"test"}, None)


def check_release():
    # An annotated tag can point at a tag object instead of the commit itself.
    commit, tagged = git("HEAD", os.environ["GITHUB_SHA"] + "^{commit}")
    require(sha(commit) == tagged, "The checkout differs from the tagged commit.")
    pulls = api(f"commits/{commit}/pulls?per_page=100")
    merged = [pr for pr in pulls if pr["merged_at"] and pr["base"]["ref"] == "main"
              and pr["merge_commit_sha"] == commit]
    require(len(pulls) < 100 and len(merged) == 1, "Tag the exact merge commit of a pull request into main.")
    pr = api(f"pulls/{number(merged[0]['number'])}")
    require(pr["number"] == merged[0]["number"] and pr["merged"] is True and pr["merge_commit_sha"] == commit,
            "The release commit differs from the merged PR.")
    head = sha(pr["head"]["sha"])
    statuses = live_status(head)
    candidate = Candidate(number(pr["number"]), head, sha(pr["base"]["sha"]),
                          sha(statuses[0]["description"].rpartition(" merge ")[2]))
    check_evidence(pr, candidate, statuses, api(f"git/commits/{commit}"))
    check_main(commit)
    return candidate


def main(argv=()):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--before-live", action="store_true", help="Require successful PR checks before live access")
    mode.add_argument("--pr", type=int, help="Check an open PR from its trusted main base before merging")
    options = parser.parse_args(argv)
    try:
        if options.before_live:
            candidate = Candidate.expected()
            require(git("HEAD") == [candidate.base_sha] and os.environ["GITHUB_SHA"] == candidate.base_sha,
                    "Run the live prerequisites on the trusted base.")
            latest_pr_run(TERRAFORM, candidate, None)
            print(f"Verified Terraform validation for {candidate.description}.")
            return 0
        candidate = check_release() if options.pr is None else check_pr(options.pr)
    except GateError as error:
        print(f"::error::{error}")
    except (OSError, subprocess.SubprocessError):
        print("::error::Unable to read GitHub test evidence or the trusted checkout.")
    except (KeyError, ValueError, TypeError, AttributeError):
        print("::error::Missing or invalid GitHub test evidence.")
    else:
        print(f"Verified component, Terraform and live Azure evidence for {candidate.description}.")
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
