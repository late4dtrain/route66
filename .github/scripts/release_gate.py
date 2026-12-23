"""Verify current PR jobs or the exact tested tree and main build of a release tag."""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path

from release import ReleaseError, read_projects, release_version, verify_packages


COMPONENTS = "component-tests.yml"
TERRAFORM = "terraform-azure-plan.yml"
COMPONENT_JOBS = {"Containers (full)", "Containers (azure-sql)", "PR and main checks"}


class GateError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise GateError(message)


def number(value):
    require(re.fullmatch("[1-9][0-9]{0,19}", str(value)), "Invalid GitHub ID.")
    return int(value)


def sha(value):
    require(re.fullmatch("[a-f0-9]{40}", value), "Invalid Git commit or tree.")
    return value


def api(path):
    result = subprocess.run(["gh", "api", "--method", "GET", f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}"],
                            check=True, capture_output=True, timeout=60)
    return json.loads(result.stdout)


def git(*refs):
    return subprocess.run(["git", "rev-parse", *refs], check=True, capture_output=True,
                          text=True, timeout=60).stdout.splitlines()


def timestamp(value):
    date = datetime.fromisoformat(value)
    require(date.tzinfo is not None, "Expected an offset-aware GitHub timestamp.")
    return date


def repo_id():
    return number(os.environ["GITHUB_REPOSITORY_ID"])


@dataclass(frozen=True)
class Candidate:
    pr_number: int
    head_sha: str
    base_sha: str
    candidate_sha: str
    head_repo: int

    @property
    def description(self):
        return f"PR {self.pr_number} merge {self.candidate_sha}"

    def matches(self, link):
        return (link["number"] == self.pr_number and link["base"]["ref"] == "main"
                and link["base"]["repo"]["id"] == repo_id() and link["head"]["repo"]["id"] == self.head_repo
                and link["base"]["sha"] == self.base_sha and link["head"]["sha"] == self.head_sha)


def completed(item):
    return item["status"] == "completed" and item["conclusion"] == "success"


def check_run(run, workflow, required, head_repo, cutoff=None):
    path = f".github/workflows/{workflow}"
    expected = api(f"actions/workflows/{workflow}")
    require(expected["state"] == "active" and expected["path"] == path
            and run["workflow_id"] == number(expected["id"]) and run["path"].partition("@")[0] == path
            and run["head_repository"]["id"] == head_repo and run["repository"]["id"] == repo_id()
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
    if workflow == COMPONENTS:
        opposite = "fork-components" if "test" in required else "test"
        require(not any(job["name"] == opposite and completed(job) for job in jobs),
                "Both the trusted and isolated component jobs ran.")


def latest(runs, workflow):
    # Never fall back to an older pass while a newer attempt is queued or failed.
    require(runs, f"No {workflow} run for this revision.")
    newest = max(number(run["run_number"]) for run in runs)
    matches = [run for run in runs if run["run_number"] == newest]
    require(len(matches) == 1, f"Ambiguous {workflow} history.")
    return matches[0]


def pr_runs(workflow, commit, pr_number):
    result = api(f"actions/workflows/{workflow}/runs?event=pull_request&head_sha={commit}&per_page=100")
    runs = result["workflow_runs"]
    require(len(runs) == result["total_count"] and all(
        run["event"] == "pull_request" and run["head_sha"] == commit for run in runs),
        f"Incomplete {workflow} history.")
    # A commit can appear in several PRs. Discard only runs identifiable as
    # another PR, before selecting the latest attempt. An ambiguous or broken
    # run for this PR must still supersede an older success.
    relevant = []
    for run in runs:
        links = run["pull_requests"]
        if links:
            if any(number(link["number"]) == pr_number for link in links):
                relevant.append(run)
        else:
            # A fork or already-merged PR can have no link in the Actions API.
            title = re.fullmatch(r"PR ([1-9][0-9]{0,19}) merge [a-f0-9]{40}", run["display_title"])
            if not title or number(title[1]) == pr_number:
                relevant.append(run)
    return relevant


def current_run(workflow, candidate):
    return latest(pr_runs(workflow, candidate.head_sha, candidate.pr_number)
                  + pr_runs(workflow, candidate.candidate_sha, candidate.pr_number), workflow)


def check_evidence(pr, candidate, merged=None):
    require(candidate.matches(pr) and pr["draft"] is False, "Expected a non-draft pull request into main.")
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

    runs = {}
    for workflow in (COMPONENTS, TERRAFORM):
        run = current_run(workflow, candidate)
        links = run["pull_requests"]
        # Fork runs and merged PRs may have no links. Both workflows put the exact
        # synthetic merge SHA into their run names, independently checked above.
        require(run["display_title"] == candidate.description
                and ((links == [] and (merged is not None or candidate.head_repo != repo_id()))
                     or (len(links) == 1 and candidate.matches(links[0]))),
                f"Unexpected {workflow} PR or revision.")
        required = {"validate"}
        if workflow == COMPONENTS:
            trusted = (candidate.head_repo == repo_id() and pr["user"]["type"] == "User"
                       and run["actor"]["type"] == "User")
            required = COMPONENT_JOBS | {"test" if trusted else "fork-components"}
        check_run(run, workflow, required, candidate.head_repo, cutoff)
        runs[workflow] = run
    for workflow, run in runs.items():
        require(current_run(workflow, candidate) == run, f"{workflow} evidence changed during verification.")


def check_pr(pr_number):
    """Run from the trusted main checkout immediately before a guarded merge."""
    path = f"pulls/{number(pr_number)}"
    pr = api(path)
    candidate = Candidate(pr_number, sha(pr["head"]["sha"]), sha(pr["base"]["sha"]),
                          sha(pr["merge_commit_sha"]), number(pr["head"]["repo"]["id"]))
    require(git("HEAD") == [candidate.base_sha] and pr["state"] == "open" and pr["mergeable"] is True
            and pr["merged_at"] is None, "Expected a mergeable open PR and its exact trusted base checkout.")
    check_evidence(pr, candidate)
    current = api(path)
    require(candidate.matches(current) and current["state"] == "open" and current["mergeable"] is True
            and current["draft"] is False and current["merge_commit_sha"] == candidate.candidate_sha
            and api("git/ref/heads/main")["object"]["sha"] == candidate.base_sha,
            "The PR or main changed during verification.")
    return candidate


def main_run(commit):
    result = api(f"actions/workflows/{COMPONENTS}/runs?event=push&branch=main&head_sha={commit}&per_page=100")
    runs = result["workflow_runs"]
    require(len(runs) == result["total_count"] and all(
        run["event"] == "push" and run["head_branch"] == "main" and run["head_sha"] == commit for run in runs),
        "Missing or incomplete main push evidence for the tagged commit.")
    return latest(runs, COMPONENTS)


def check_main(commit):
    run = main_run(commit)
    check_run(run, COMPONENTS, COMPONENT_JOBS | {"test"}, repo_id())
    require(main_run(commit) == run, "Main evidence changed during verification.")


def current_tag(name, event_sha, commit):
    # A rerun retains the original event even if the ref has moved or disappeared.
    ref = api(f"git/ref/tags/{name}")
    require(ref["ref"] == f"refs/tags/{name}", "Unexpected release tag ref.")
    target = ref["object"]
    original = sha(target["sha"])
    if target["type"] == "tag":
        annotated = api(f"git/tags/{original}")
        require(annotated["sha"] == original and annotated["tag"] == name, "Unexpected annotated tag.")
        target = annotated["object"]
    require(target["type"] == "commit" and target["sha"] == commit and event_sha in (original, commit),
            "The current release tag differs from the event or checkout.")
    return original


def package_evidence(directory, version, commit):
    # The uploader, verifier and publisher must all refer to one immutable artifact
    # from this attempt. An earlier attempt can still have successful job outputs.
    attempt = number(os.environ["GITHUB_RUN_ATTEMPT"])
    run = number(os.environ["GITHUB_RUN_ID"])
    require(number(os.environ["PLANNED_ATTEMPT"]) == attempt and os.environ["PLANNED_COMMIT"] == commit,
            "Re-run all jobs to verify the exact planned release attempt.")
    artifact_id = number(os.environ["ARTIFACT_ID"])
    expected = f"packages-{version}-{attempt}"
    artifacts = api(f"actions/runs/{run}/artifacts?name={expected}&per_page=2")
    require(artifacts["total_count"] == len(artifacts["artifacts"]) == 1, "Missing or ambiguous package artifact.")
    item, = artifacts["artifacts"]
    digest = os.environ["ARTIFACT_DIGEST"].removeprefix("sha256:")
    require(re.fullmatch("[a-f0-9]{64}", digest) and item["digest"] == "sha256:" + digest
            and item["id"] == artifact_id and item["name"] == expected
            and item["expired"] is False and item["size_in_bytes"] > 0,
            "The package artifact differs from the verified upload.")
    if item.get("workflow_run") is not None:
        require(item["workflow_run"]["id"] == run and item["workflow_run"]["head_sha"] == commit,
                "Wrong package workflow run or revision.")

    projects = read_projects()
    require(projects and os.environ["PACKAGE_IDS"] == " ".join(projects), "Unexpected package dependency order.")
    verify_packages(directory, projects, version)
    # Match GNU sha256sum over each verified regular file, then hash that ordered
    # inventory. The NuGet job can compare the exact bytes without running checkout code.
    inventory = hashlib.sha256()
    for path in sorted(directory.iterdir(), key=lambda p: p.name):
        with path.open("rb") as source:
            checksum = hashlib.file_digest(source, "sha256").hexdigest()
        inventory.update(f"{checksum} *{path.name}\n".encode())
    return inventory.hexdigest()


def check_release_actors():
    # Reruns inherit the original actor's privileges even when a writer requested them.
    original = os.environ["GITHUB_ACTOR"]
    for login in dict.fromkeys((original, os.environ["GITHUB_TRIGGERING_ACTOR"])):
        require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9-]{0,38}", login), "Expected a GitHub user.")
        access = api(f"collaborators/{login}/permission")
        user = access["user"]
        require(access["permission"] == "admin" and user["type"] == "User"
                and user["login"].lower() == login.lower()
                and (login != original or user["id"] == number(os.environ["GITHUB_ACTOR_ID"])),
                "Only current repository administrators can initiate or re-run a release.")


def check_release(packages=None):
    # Keep the offline PR checker independent of the Azure workflow modules.
    from azure_scope import require_route66_job
    require_route66_job()
    name = os.environ["GITHUB_REF_NAME"]
    version = release_version(name)
    ref = f"refs/tags/{name}"
    # Leave room for package IDs and extensions in the published filenames.
    require(len(name) <= 180 and os.environ["GITHUB_EVENT_NAME"] == "push"
            and os.environ["GITHUB_REF"] == ref and os.environ["GITHUB_REF_PROTECTED"] == "true"
            and os.environ["GITHUB_REF_TYPE"] == "tag" and os.environ["RUNNER_ENVIRONMENT"] == "github-hosted"
            and os.environ["GITHUB_WORKFLOW_REF"] == f"{os.environ['GITHUB_REPOSITORY']}/.github/workflows/release.yml@{ref}",
            "Expected a protected version tag in the release workflow.")
    check_release_actors()
    event_sha = sha(os.environ["GITHUB_SHA"])
    commit, tagged = git("HEAD", event_sha + "^{commit}")
    require(sha(commit) == tagged, "The checkout differs from the tagged commit.")
    tag_object = current_tag(name, event_sha, commit)
    require(sha(os.environ["PUSH_SHA"]) in (tag_object, commit), "Release object differs from the push.")
    outputs = {"tag_object": tag_object}
    if packages is not None:
        require(os.environ["PLANNED_TAG_OBJECT"] == tag_object, "The original release tag was replaced.")
        outputs["inventory"] = package_evidence(packages, version, commit)
    pulls = api(f"commits/{commit}/pulls?per_page=100")
    merged = [pr for pr in pulls if pr["merged_at"] and pr["base"]["ref"] == "main"
              and pr["merge_commit_sha"] == commit]
    require(len(pulls) < 100 and len(merged) == 1, "Tag the exact merge commit of a pull request into main.")
    pr = api(f"pulls/{number(merged[0]['number'])}")
    require(pr["number"] == merged[0]["number"] and pr["merged"] is True and pr["merge_commit_sha"] == commit,
            "The release commit differs from the merged PR.")

    # After merge, merge_commit_sha points to the real merge or squash commit.
    # Recover the previous synthetic SHA from the workflow, never the PR title.
    head = sha(pr["head"]["sha"])
    run = latest(pr_runs(COMPONENTS, head, pr["number"]), COMPONENTS)
    require(completed(run), "The latest PR component checks did not pass.")
    title = re.fullmatch(rf"PR {number(pr['number'])} merge ([a-f0-9]{{40}})", run["display_title"])
    require(title, "Missing the tested PR merge SHA.")
    candidate = Candidate(pr["number"], head, sha(pr["base"]["sha"]), title[1], number(pr["head"]["repo"]["id"]))
    check_evidence(pr, candidate, api(f"git/commits/{commit}"))
    check_main(commit)
    require(current_tag(name, event_sha, commit) == tag_object, "The release tag changed during verification.")
    if "GITHUB_OUTPUT" in os.environ:
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            for key, value in outputs.items():
                print(f"{key}={value}", file=output)
    return candidate


def main(argv=()):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--pr", type=int, help="Check an open PR from its trusted main base before merging")
    mode.add_argument("--packages", type=Path, help="Recheck the downloaded package artifact before publication")
    options = parser.parse_args(argv)
    try:
        candidate = check_release(options.packages) if options.pr is None else check_pr(options.pr)
    except GateError as error:
        print(f"::error::{error}")
    except (OSError, subprocess.SubprocessError):
        print("::error::Unable to read GitHub test evidence or the trusted checkout.")
    except (KeyError, ValueError, TypeError, AttributeError, ReleaseError):
        print("::error::Missing or invalid GitHub test evidence.")
    else:
        print(f"Verified component, container and Terraform evidence for {candidate.description}.")
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
