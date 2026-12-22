# Readiness before live Azure tests

Keep Route66 private. A missing prerequisite blocks activation. This audit does not grant access, run workflows, contact Azure, provision infrastructure or publish packages.

## Check repository settings

Run from a trusted checkout with Python 3 and a read-authorised GitHub CLI session. Use only repository read permissions for metadata, administration, Actions, variables and secrets. Never pass credentials as command arguments.

```sh
python3 -B build/azure_readiness.py
```

The [audit](../../build/azure_readiness.py) makes only GitHub REST GET requests for `late4dtrain/route66`. It checks the private repository and default branch, main protections, [OIDC settings](https://docs.github.com/en/rest/actions/oidc#get-the-customization-template-for-an-oidc-subject-claim-for-a-repository), [secret names](https://docs.github.com/en/rest/actions/secrets#list-repository-secrets) and [repository variables](https://docs.github.com/en/rest/actions/variables#list-repository-variables). It reads variable values in memory for validation and reports predefined setting names and findings only. Secret values are unavailable. Disable shell tracing and avoid recording raw API responses.

Exit code 1 means at least one check is blocked or unverified. Disabled rollout switches intentionally produce this result during preparation. Exit code 0 covers only the requested diagnostics. Review the following separately.

- **Branch and tag controls.** Verify enforced independent review, current approvals, strict required checks, bypass permissions, release tag creation and update restrictions, runner group access, workflow writers and every identity with repository write access. Inspect both classic protection and inherited rulesets. The audit recognises a complete classic policy or a matching set of active branch rules. Manually assess equivalent split policies. The expected statuses are `test`, `Containers (full)`, `Containers (azure-sql)`, `validate`, `Azure prerequisites` and `Route66 / Azure integration`. Verify the [actual run evidence](terraform/README.md#pr-execution-and-the-merge-check) before merging.
- **Identity.** An omitted `use_immutable_subject` field or `use_default` alone proves nothing about the actual subject. Inspect the repository setting and require a separately authorised [main preflight](../../.github/workflows/azure-preflight.yml) on reviewed code. Confirm the [immutable subject](https://docs.github.com/en/actions/reference/security/oidc) binds the owner ID, repository ID and exact ref. Authorise tag trust separately. Reviewers must independently verify the secret targets, separate clients and actual permissions.
- **Private GitHub Free organisation.** Private [branch protections](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches) and [larger managed runners](https://docs.github.com/en/actions/concepts/runners/larger-runners) require an eligible plan. Keep live access blocked until controls and networking are available. Changing visibility is outside this setup.

## Choose a fixed network path

The SQL firewall admits exactly one approved public IPv4 per role. The standard hosted Ubuntu label offers no stable egress guarantee. Do not copy an address from one job, allow all Azure services, open a CIDR range or discover and grant an address supplied by candidate code.

| GitHub-managed option | Fit for this deployment |
|---|---|
| [Private networking for larger runners](https://docs.github.com/en/organizations/managing-organization-settings/about-azure-private-networking-for-github-hosted-runners-in-your-organization) on an eligible organisation plan | Use isolated Linux x64 runner groups and dedicated subnets. Have the network owner design explicit outbound routing through a [NAT gateway](https://learn.microsoft.com/en-us/azure/nat-gateway/nat-overview) with a single static public IP per path. Runner NICs remain dynamic. Confirm that SQL itself sees the expected source, including any service endpoint or alternate routing effects. |
| [GitHub-managed static ranges](https://docs.github.com/en/actions/reference/runners/larger-runners) on eligible Enterprise Cloud Linux runners | A pool can egress from multiple addresses. A range alone cannot satisfy the single-address policy. Require a guaranteed one-address path for each role or use the separately reviewed network design above. |

Use distinct setup and test runner labels, even ignoring case. Verify that the labels select separate pools. Restrict each group to approved workflows and the private repository. Isolate candidate jobs from privileged runners, cloud metadata and other internal workloads. Confirm outbound DNS, HTTPS, Azure SQL routing and the service endpoints used by the tests. Review runner charges, persistent networking costs and teardown ownership before purchase. The disposable Terraform root cannot remove shared network infrastructure.

## Verify actual runners

Use separate disposable jobs on the intended labels from reviewed code. Supply only the matching approved address via the environment mapping below. No GitHub token, Azure credentials or OIDC permission is needed. Do not run these commands on a workstation to certify a hosted runner.

| Runner | Map from repository variable | Command |
|---|---|---|
| Setup | `ROUTE66_SQL_SETUP_IPV4` to `AZURE_SQL_SETUP_IPV4` | `python3 -B build/azure_readiness.py --runner setup` |
| Test | `ROUTE66_SQL_TEST_IPV4` to `AZURE_SQL_TEST_IPV4` | `python3 -B build/azure_readiness.py --runner test` |

Each runner sends HTTPS GET requests to `api.ipify.org` and `checkip.amazonaws.com`. Both services see the source IP and must agree with the approved public address. Repeat across fresh jobs. Only the network owner can confirm that egress remains fixed. Test mode also inspects the local Docker context, server version and [engine information](https://docs.docker.com/reference/cli/docker/system/info/) for Linux x64, bridge networking and seccomp. It never pulls images or creates containers. Confirm capacity and actual container isolation in the separate container checks.

## Stage activation

1. Verify the [settings inventory](terraform/README.md#github-actions-setup), independent human reviewers, agreement with the [bootstrap operator](bootstrap/README.md), provider readiness, denied access to neighbouring state and resource scopes, budgets, alerts and recovery contact. Keep deployment, PR and release switches off.
2. After access approval, prepare recovery first with `ROUTE66_AZURE_RECOVERY_ENABLED`. Confirm `ROUTE66_CI_SQL_SERVER` only under the approved licence terms. Obtain separate spend approval before enabling `ROUTE66_AZURE_ENABLED` for a controlled trial. Restrict tags first, since deployment enablement also affects releases.
3. Prove the full suite, real SQL inventory, access denial, interrupted-run recovery, empty resource group, identity revocation and artifact purge. Only then consider `ROUTE66_AZURE_PR_ENABLED`. Keep recovery available while any attempt is unresolved.
4. Require separate release approval before `ROUTE66_RELEASE_SQL_SERVER` and any tag. Both prereleases and stable releases require successful pre-merge evidence and fresh live validation. This audit never authorises merge or publication.
