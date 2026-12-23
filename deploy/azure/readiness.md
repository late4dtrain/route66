# Readiness before live Azure tests

Route66 is public. PRs and pushes to `main` run component and container checks without Azure. PRs also validate Terraform with mocks. Live Azure tests run only by manual dispatch on `main` or as part of an approved prerelease or stable release tag. This audit checks readiness for those live paths. It does not grant access, run workflows, contact Azure, provision infrastructure or publish packages.

## Check repository settings

Run from a trusted checkout with Python 3 and a read-authorised GitHub CLI session. Use only repository read permissions for metadata, administration, Actions, variables and secrets. Never pass credentials as command arguments. For a nonpublishing rehearsal on protected `main`, run the manual audit.

```sh
python3 -B build/azure_readiness.py --manual-only
```

This mode retains the branch, identity, runner and manual activation checks. It omits only `AZURE_RELEASE_CLIENT_ID` and `ROUTE66_RELEASE_SQL_SERVER`. Keep release access disabled until separately approved. The manual audit does not establish whether release access is disabled. Before a prerelease or stable release, run the full audit.

```sh
python3 -B build/azure_readiness.py
```

The [audit](../../build/azure_readiness.py) makes only GitHub REST GET requests for `late4dtrain/route66`. It requires a public, unarchived repository with `main` as the default branch and rejects forks. It compares both numeric IDs with the [reviewed GitHub identity](../../build/azure_scope.py). A transfer or repository replacement requires a new identity review. It also checks main protections, [OIDC settings](https://docs.github.com/en/rest/actions/oidc#get-the-customization-template-for-an-oidc-subject-claim-for-a-repository), [secret names](https://docs.github.com/en/rest/actions/secrets#list-repository-secrets) and [repository variables](https://docs.github.com/en/rest/actions/variables#list-repository-variables). It reads variable values in memory for validation and reports predefined setting names and findings only. Secret values are unavailable. Disable shell tracing and avoid recording raw API responses.

Exit code 1 means at least one check is blocked or unverified. Keep deployment switches off until approved, even when the audit reports pending activation. A pending Azure rollout has no effect on PR checks. Exit code 0 covers only the requested diagnostics. Review the following separately.

- **Branch controls.** Require strict `PR and main checks` and `validate` on every PR into `main`. The first check aggregates the correct component path and both verified container suites. The second checks all Terraform roots offline. Require an independent approval on the latest revision. Configure [classic protection](https://docs.github.com/en/rest/branches/branch-protection) or [rulesets](https://docs.github.com/en/rest/repos/rules) with at least one approval and either stale approval dismissal or last-push approval. Prevent force pushes and deletion. Enforce classic protection for administrators. The audit recognises a complete classic policy or a matching set of active rules. Review inherited policies, exceptions, bypass access, job sources and [actual run evidence](terraform/README.md#pr-execution-and-the-merge-check) manually.
- **Tag and workflow controls.** Protect tag creation and prohibit moves and deletion. Review runner group access, workflow writers and every identity with repository write access. Limit access to the manual and tag workflows and verify each exact commit before approving spending. Manual integration never publishes.
- **Identity.** An omitted `use_immutable_subject` field or `use_default` alone proves nothing about the actual subject. Inspect the repository setting and require a separately authorised [main preflight](../../.github/workflows/azure-preflight.yml) on reviewed code. Confirm the [immutable subject](https://docs.github.com/en/actions/reference/security/oidc) binds the owner ID, repository ID and exact ref. Authorise tag trust separately. Reviewers must independently verify the secret targets, separate clients and actual permissions.
- **Public repository.** GitHub Free supports [branch protection](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches) for public repositories. [Larger managed runners](https://docs.github.com/en/actions/concepts/runners/larger-runners) require an eligible plan. Keep live access blocked until controls and networking are available.

## Choose a fixed network path

The SQL firewall admits exactly one approved public IPv4 per role. The standard hosted Ubuntu label offers no stable egress guarantee. Do not copy an address from one job, allow all Azure services, open a CIDR range or discover and grant an address supplied by candidate code.

| GitHub-managed option | Fit for this deployment |
|---|---|
| [Private networking for larger runners](https://docs.github.com/en/organizations/managing-organization-settings/about-azure-private-networking-for-github-hosted-runners-in-your-organization) on an eligible organisation plan | Use isolated Linux x64 runner groups and dedicated subnets. Have the network owner design explicit outbound routing through a [NAT gateway](https://learn.microsoft.com/en-us/azure/nat-gateway/nat-overview) with a single static public IP per path. Runner NICs remain dynamic. Confirm that SQL itself sees the expected source, including any service endpoint or alternate routing effects. |
| [GitHub-managed static ranges](https://docs.github.com/en/actions/reference/runners/larger-runners) on eligible Enterprise Cloud Linux runners | A pool can egress from multiple addresses. A range alone cannot satisfy the single-address policy. Require a guaranteed one-address path for each role or use the separately reviewed network design above. |

**Keep trusted self-hosted runners inaccessible to public PRs.** A contributor can propose workflow changes that target a runner by label. GitHub [warns against self-hosted runners for public repositories](https://docs.github.com/en/actions/reference/security/secure-use#hardening-for-self-hosted-runners). Use disposable GitHub-hosted runners for PRs. Leave live access disabled if platform controls cannot restrict Azure runner groups to reviewed workflows on approved refs in this repository.

Use distinct setup and test runner labels, even ignoring case. The integration workflow checks `ROUTE66_AZURE_SETUP_RUNNER` and `ROUTE66_AZURE_TEST_RUNNER` on a hosted runner before scheduling either live job. The Terraform workflow checks the same labels before plan, apply and provision. Both use `python3 -B build/azure_readiness.py --runner-labels`, which reads the two environment variables locally and rejects missing, malformed, generic or duplicate labels. Cleanup, manual destruction and scheduled recovery remain available if the labels have been removed.

Verify that the labels select separate pools and the runner groups enforce access restrictions. The label check cannot establish either property. Isolate candidate jobs from privileged runners, cloud metadata and other internal workloads. Confirm outbound DNS, HTTPS, Azure SQL routing and the service endpoints used by the tests. Review runner charges, persistent networking costs and teardown ownership before purchase. The disposable Terraform root cannot remove shared network infrastructure.

## Verify actual runners

Use separate disposable jobs on the intended labels from reviewed code. Supply only the matching approved address via the environment mapping below. No GitHub token, Azure credentials or OIDC permission is needed. Do not run these commands on a workstation to certify a hosted runner.

| Runner | Map from repository variable | Command |
|---|---|---|
| Setup | `ROUTE66_SQL_SETUP_IPV4` to `AZURE_SQL_SETUP_IPV4` | `python3 -B build/azure_readiness.py --runner setup` |
| Test | `ROUTE66_SQL_TEST_IPV4` to `AZURE_SQL_TEST_IPV4` | `python3 -B build/azure_readiness.py --runner test` |

Each runner sends HTTPS GET requests to `api.ipify.org` and `checkip.amazonaws.com`. Both services see the source IP and must agree with the approved public address. Repeat across fresh jobs. Only the network owner can confirm that egress remains fixed. Test mode also inspects the local Docker context, server version and [engine information](https://docs.docker.com/reference/cli/docker/system/info/) for Linux x64, bridge networking and seccomp. It never pulls images or creates containers. Confirm capacity and actual container isolation in the separate container checks.

## Stage activation

1. Verify the [settings inventory](terraform/README.md#github-actions-setup), independent human reviewers, agreement with the [bootstrap operator](bootstrap/README.md), provider readiness, denied access to neighbouring state and resource scopes, budgets, alerts and recovery contact. Keep new deployments and release access off.
2. After access approval, prepare recovery first with `ROUTE66_AZURE_RECOVERY_ENABLED`. Confirm `ROUTE66_CI_SQL_SERVER` only under the approved licence terms. Obtain separate spend approval before enabling `ROUTE66_AZURE_ENABLED` for a controlled trial. Restrict tags first, since deployment enablement also affects releases.
3. Use the [manual trial](terraform/README.md#first-authorised-trial) on reviewed `main` to prove the full suite, real SQL inventory, access denial, interrupted-run recovery, empty resource group, identity revocation and artifact purge. Keep recovery available while any attempt is unresolved.
4. Require separate release approval before `ROUTE66_RELEASE_SQL_SERVER` and any tag. Both prereleases and stable releases require passing PR checks, a successful main push on the exact merge commit and their own fresh live tests and cleanup. Review each tag's [exact trust](federation.md) separately. This audit never authorises merge or publication.
