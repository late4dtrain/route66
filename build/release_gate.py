"""Require successful PR component tests for the exact commit being released."""

import json
import os
import re
import subprocess
import sys
from datetime import datetime


class GateError(Exception):
    pass


def command(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True, timeout=60).stdout


def api(path):
    return json.loads(command("gh", "api", "--method", "GET", f"repos/{os.environ['GITHUB_REPOSITORY']}/{path}"))


def check_release():
    # An annotated tag can point at a tag object instead of the commit itself.
    commit, tagged = command("git", "rev-parse", "HEAD", os.environ["GITHUB_SHA"] + "^{commit}").splitlines()
    if commit != tagged or not re.fullmatch("[0-9a-f]{40}", commit):
        raise GateError("The checkout differs from the tagged commit.")

    pulls = api(f"commits/{commit}/pulls?per_page=100")
    merged = [pr for pr in pulls if pr["merged_at"] and pr["base"]["ref"] == "main"
              and pr["merge_commit_sha"] == commit]
    if len(merged) != 1:
        raise GateError("Tag the exact merge commit of a pull request into main.")

    pr = merged[0]
    head = pr["head"]["sha"]
    if not re.fullmatch("[0-9a-f]{40}", head):
        raise GateError("GitHub did not return a valid PR head commit.")

    # Fetch failures and pending runs too. Filtering for success can hide a newer failed run.
    result = api(f"actions/workflows/component-tests.yml/runs?event=pull_request&head_sha={head}&per_page=100")
    runs = result["workflow_runs"]
    if len(runs) != result["total_count"]:
        raise GateError("GitHub returned an incomplete list of Component tests runs for the PR head.")

    matching = [run for run in runs if run["event"] == "pull_request" and run["head_sha"] == head
                and run["path"].partition("@")[0] == ".github/workflows/component-tests.yml"
                and any(link["number"] == pr["number"] and link["base"]["ref"] == "main"
                        for link in run["pull_requests"])]
    if not matching:
        raise GateError("No Component tests run was linked to this PR and its final head commit.")
    latest = max(matching, key=lambda run: run["run_number"])
    if latest["status"] != "completed" or latest["conclusion"] != "success":
        raise GateError("The latest Component tests run for the PR did not pass.")
    if datetime.fromisoformat(latest["updated_at"]) > datetime.fromisoformat(pr["merged_at"]):
        raise GateError("The latest Component tests run must have passed before the PR was merged.")

    print(f"Verified Component tests run {latest['id']} for merged PR #{pr['number']}.")


def main():
    try:
        check_release()
    except GateError as error:
        print(f"::error::{error}")
    except (OSError, subprocess.SubprocessError):
        print("::error::Unable to read release evidence. Check the Git checkout and GitHub Actions and PR read access.")
    except (KeyError, ValueError, TypeError, AttributeError):
        print("::error::Missing or invalid GitHub release evidence.")
    else:
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main())
