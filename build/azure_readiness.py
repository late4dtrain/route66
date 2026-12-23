"""Read-only operator diagnostics. No Azure credentials, deployment or workflow dispatch."""

import argparse
import http.client
import ipaddress
import json
import os
import re
import subprocess
import sys

from azure_access import check_egress
from azure_scope import GUID, REPOSITORY, is_route66_repository
from local_services import Services, clean_env

MANUAL_SECRETS = (
    "AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_SUBSCRIPTION_ID",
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


def inventory(kind):
    data = get(f"/actions/{kind}?per_page=100", pages=True)
    items = {item["name"]: item["value"] if kind == "variables" else None
             for page in data for item in page[kind]}
    if not data or any(page["total_count"] != len(items) for page in data):
        raise ValueError("Incomplete inventory")
    return items


def valid_ip(value):
    try:
        address = ipaddress.IPv4Address(value)
        return address.is_global and not address.is_multicast and str(address) == value
    except ValueError:
        return False


def runner(value):
    return (re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}", value)
            and not value.lower().startswith(("ubuntu-", "windows-", "macos-"))
            and value.lower() not in ("self-hosted", "linux", "windows", "macos", "x64", "arm", "arm64"))


def runner_labels(values):
    names = ("ROUTE66_AZURE_SETUP_RUNNER", "ROUTE66_AZURE_TEST_RUNNER")
    problems = ["Missing or invalid " + name for name in names if not runner(values.get(name, ""))]
    if not problems and values[names[0]].lower() == values[names[1]].lower():
        problems.append("Use separate setup and test runner labels")
    return problems


def settings(manual_only=False):
    values = inventory("variables")
    validators = {
        "BOOTSTRAP_ACCOUNT": lambda v: re.fullmatch("[a-z0-9]{3,24}", v),
        "BOOTSTRAP_CONTAINER": lambda v: "--" not in v and re.fullmatch("[a-z0-9][a-z0-9-]{1,61}[a-z0-9]", v),
        "PLAN_SQL_ADMIN_ID": lambda v: re.fullmatch(GUID, v) and v.strip("0-"),
        "PLAN_SQL_ADMIN_LOGIN": lambda v: re.fullmatch("[A-Za-z0-9][A-Za-z0-9_.@-]{0,127}", v),
        "SQL_SETUP_IPV4": valid_ip, "SQL_TEST_IPV4": valid_ip,
    }
    problems = runner_labels(values)
    if not re.fullmatch("[a-z][a-z0-9]{1,30}", values.get("ROUTE66_AZURE_LOCATION") or "westeurope"):
        problems.append("Invalid ROUTE66_AZURE_LOCATION")
    for suffix, valid in validators.items():
        name = "ROUTE66_" + suffix
        if not valid(values.get(name, "")):
            problems.append("Missing or invalid " + name)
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
    mode.add_argument("--runner-labels", action="store_true", help="Check only the two runner labels in the environment")
    mode.add_argument("--runner", choices=("setup", "test"), help="Check only this runner, without GitHub API calls")
    args = parser.parse_args(argv)
    if args.runner_labels:
        checks = [("Dedicated setup and test labels", lambda: runner_labels(os.environ))]
    elif args.runner:
        def egress():
            check_egress("AZURE_SQL_" + args.runner.upper() + "_IPV4")
            return []
        checks = [("Approved static egress", egress)]
        if args.runner == "test":
            checks.append(("Local Docker", docker))
    else:
        if args.manual_only:
            print("Manual trial only. Release credentials and activation are outside this audit.")
        checks = [("Public repository", repository), ("Branch safeguards", protection), ("OIDC settings", oidc),
                  ("Repository secret names", lambda: secrets(args.manual_only)),
                  ("Repository variables and activation", lambda: settings(args.manual_only))]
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
    print("Diagnostics only. Operator verification and separate approvals remain required.")
    return int(blocked)


if __name__ == "__main__":
    sys.exit(main())
