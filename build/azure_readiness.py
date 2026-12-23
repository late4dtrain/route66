"""Read-only operator diagnostics. No Azure credentials, deployment or workflow dispatch."""

import argparse
import http.client
import json
import os
import re
import subprocess
import sys

from azure_scope import REPOSITORY, is_route66_repository
from local_services import Services, clean_env

MANUAL_SECRETS = (
    "AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_SUBSCRIPTION_ID", "ROUTE66_AZURE_IDENTITIES",
    "AZURE_TEST_RESOURCE_GROUP", "TERRAFORM_STATE_RESOURCE_GROUP_NAME",
    "TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "TERRAFORM_STATE_CONTAINER_NAME",
)
SECRETS = MANUAL_SECRETS + ("AZURE_RELEASE_CLIENT_ID",)
MANUAL_SWITCHES = ("AZURE_RECOVERY_ENABLED", "CI_SQL_SERVER", "AZURE_ENABLED")
SWITCHES = MANUAL_SWITCHES + ("RELEASE_SQL_SERVER",)
# Only the aggregate runs unconditionally across the internal and isolated
# component paths. Terraform validation runs on PRs, independently of Azure.
CHECKS = {"PR and main checks", "validate"}
ERRORS = (OSError, http.client.HTTPException, subprocess.SubprocessError, ValueError, LookupError, TypeError,
          AttributeError, RuntimeError)


def get(path, *, pages=False):
    args = ["gh", "api", "--hostname", "github.com", "--method", "GET",
            "-H", "X-GitHub-Api-Version: 2026-03-10", f"repos/{REPOSITORY}{path}"]
    if pages:
        args.extend(["--paginate", "--slurp"])
    env = {**clean_env(), "GH_PROMPT_DISABLED": "1", "GH_NO_UPDATE_NOTIFIER": "1"}
    for key in ("GH_TOKEN", "GITHUB_TOKEN", "GH_CONFIG_DIR", "XDG_CONFIG_HOME"):
        if key in os.environ:
            env[key] = os.environ[key]
    result = subprocess.run(args, env=env, capture_output=True, check=True, timeout=30)
    return json.loads(result.stdout)


def inventory(kind, base="/actions"):
    data = get(f"{base}/{kind}?per_page=100", pages=True)
    items = {item["name"]: item["value"] if kind == "variables" else None
             for page in data for item in page[kind]}
    if not data or any(page["total_count"] != len(items) for page in data):
        raise ValueError("Incomplete inventory")
    return items


def environment(name):
    base = "/environments/" + name
    info = get(base)
    rules = info["protection_rules"]
    policy = info["deployment_branch_policy"]
    if (info["name"] != name or info.get("can_admins_bypass") is not False
            or not isinstance(rules, list) or any(rule["type"] != "branch_policy" for rule in rules)
            or policy["protected_branches"] is not False or policy["custom_branch_policies"] is not True):
        return ["Require selected tags without reviewers, waits, custom gates or administrator bypass"]
    selected = get(base + "/deployment-branch-policies?per_page=100")
    if (type(selected["total_count"]) is not int or selected["total_count"] != 1
            or len(selected["branch_policies"]) != 1 or selected["branch_policies"][0]["name"] != "v*"
            or selected["branch_policies"][0].get("type") != "tag"):
        return ["Require exactly one tag rule v* and no branches"]
    # Environment secrets override repository secrets. Both environments are dedicated.
    expected = {"NUGET_USER"} if name == "nuget" else set()
    if inventory("secrets", base).keys() != expected:
        return ["Use only NUGET_USER in nuget and no secrets in azure-release"]
    return []


def settings(manual_only=False):
    values = inventory("variables")
    problems = []
    if not re.fullmatch("[a-z][a-z0-9]{1,30}", values.get("ROUTE66_AZURE_LOCATION") or "westeurope"):
        problems.append("Invalid ROUTE66_AZURE_LOCATION")
    switches = MANUAL_SWITCHES if manual_only else SWITCHES
    for suffix in switches:
        name = "ROUTE66_" + suffix
        if values.get(name) != "true":
            problems.append("Activation pending or noncanonical " + name)
    if (values.get("ROUTE66_AZURE_ENABLED", "").lower() == "true"
            and values.get("ROUTE66_AZURE_RECOVERY_ENABLED", "").lower() != "true"):
        problems.append("Deployment switch enabled without recovery")
    return problems


def current_review(policy, stale_key):
    count = policy.get("required_approving_review_count")
    return (type(count) is int and count >= 1
            and (policy.get(stale_key) is True or policy.get("require_last_push_approval") is True))


def protection():
    if get("/branches/main")["protected"] is not True:
        return ["Protect main before activation"]
    try:
        classic = get("/branches/main/protection")
        status = classic["required_status_checks"]
        if (status["strict"] is True and CHECKS.issubset(status["contexts"])
                and current_review(classic["required_pull_request_reviews"], "dismiss_stale_reviews")
                and classic["enforce_admins"]["enabled"] is True
                and classic["allow_force_pushes"]["enabled"] is False
                and classic["allow_deletions"]["enabled"] is False):
            return []
    except ERRORS:
        pass
    rules = get("/rules/branches/main")
    types = {rule["type"] for rule in rules}
    review = any(rule["type"] == "pull_request" and current_review(rule["parameters"], "dismiss_stale_reviews_on_push")
                 for rule in rules)
    strict = any(rule["type"] == "required_status_checks" and
                 rule["parameters"]["strict_required_status_checks_policy"] is True and
                 CHECKS.issubset(item["context"] for item in rule["parameters"]["required_status_checks"])
                 for rule in rules)
    if not (review and strict and {"non_fast_forward", "deletion"} <= types):
        return ["Require current approvals, strict checks ('PR and main checks' and 'validate'), "
                "and protection against force pushes and deletions"]
    return []


def oidc():
    template = get("/actions/oidc/customization/sub")
    if template.get("use_immutable_subject") is not True:
        return ["Immutable OIDC subject unconfirmed. Verify the setting and the trusted main preflight"]
    if template.get("use_default") is True or (
            template.get("use_default") is False and template.get("include_claim_keys") == ["repo", "context"]):
        return []
    return ["Verify the OIDC subject template and the trusted main preflight"]


def secrets(manual_only=False):
    present = inventory("secrets")
    required = MANUAL_SECRETS if manual_only else SECRETS
    return ["Missing repository secret " + name for name in required if name not in present]


def repository():
    if not is_route66_repository(get("")):
        return ["Expected the public Route66 repository with verified IDs and default branch main"]
    return []


def docker():
    local = Services("audit", clean_env(), {})
    local.check_engine()
    info = json.loads(local.docker("info", "--format", "{{json .}}"))
    if (info["OSType"] != "linux" or info["Architecture"] not in ("amd64", "x86_64")
            or "bridge" not in info["Plugins"]["Network"]
            or not any(option.startswith("name=seccomp") for option in info["SecurityOptions"])):
        return ["Require local Linux x64 Docker with bridge networking and seccomp"]
    return []


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--manual-only", action="store_true", help="Audit GitHub prerequisites for a manual trial only")
    mode.add_argument("--runner", choices=("setup", "test"), help="Check only this runner, without GitHub API calls")
    args = parser.parse_args(argv)
    if args.runner:
        def hosted():
            expected = {"RUNNER_ENVIRONMENT": "github-hosted", "RUNNER_OS": "Linux", "RUNNER_ARCH": "X64"}
            if any(os.environ.get(name) != value for name, value in expected.items()):
                return ["Use a standard GitHub-hosted Linux x64 runner"]
            return []
        checks = [("Hosted runner", hosted)]
        if args.runner == "test":
            checks.append(("Local Docker", docker))
    else:
        if args.manual_only:
            print("Manual trial only. Release credentials and activation are outside this audit.")
        checks = [("Public repository", repository), ("Branch safeguards", protection), ("OIDC settings", oidc),
                  ("Repository secret names", lambda: secrets(args.manual_only)),
                  ("Repository variables and activation", lambda: settings(args.manual_only))]
        if not args.manual_only:
            checks.extend([("Azure release environment", lambda: environment("azure-release")),
                           ("NuGet environment", lambda: environment("nuget"))])
    blocked = False
    for title, check in checks:
        try:
            problems = check()
        except ERRORS:
            # Never print gh, Docker, network, JSON or environment diagnostics.
            problems = ["Unavailable or incomplete evidence"]
        if problems:
            blocked = True
            for problem in problems:
                print(f"[BLOCKED] {title} - {problem}")
        else:
            print(f"[OK] {title}")
    print("Diagnostics only. Verify the one-time setup and release policy before activation.")
    return int(blocked)


if __name__ == "__main__":
    sys.exit(main())
