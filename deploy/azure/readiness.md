# Readiness before live Azure tests

PRs and ordinary pushes to `main` run offline checks. Live Azure execution is limited to a manual rehearsal on protected `main` or an authorised release tag. Grant access and approve the budget once before activation. Thereafter the checks, tests and cleanup decide whether a tag can publish. No operator needs to issue grants, approve teardown or release each run.

## Check repository settings

Use a trusted checkout and a read-authorised GitHub CLI session. Grant read access to repository metadata, administration, Actions, variables, secrets and environments. Keep tokens out of arguments. Disable tracing and keep raw API responses private.

For a nonpublishing rehearsal on `main` run the manual audit.

```sh
python3 -B build/azure_readiness.py --manual-only
```

It checks the [manual settings](terraform/README.md#github-actions-setup), repository identity, branch policy and immutable OIDC setting. It omits the release client, release SQL switch and both release environments. Keep release access off until the rehearsal succeeds. The manual audit cannot confirm that releases are disabled.

### Temporary solo rehearsal

Through 22 January 2027 UTC, a sole maintainer can opt in for a manual, nonpublishing rehearsal only. Use the earliest approved end date. Without an independent reviewer, a mistake or a compromised administrator can affect Azure. Review the exact workflow changes and the latest test evidence before proceeding.

```sh
python3 -B build/azure_readiness.py --manual-only --solo-until 2027-01-22
```

This alternative to the approval count requires a classic main PR rule with zero approvals, no bypass, resolved discussions, strict `PR and main checks` and `validate`, and no force pushes or deletion. A second, active main update ruleset must restrict merging to repository administrators via pull requests only. Inspect its bypass list with an existing authorised administrator session. GitHub [hides the list from callers without ruleset write access](https://docs.github.com/en/rest/repos/rules#get-a-repository-ruleset). Missing evidence blocks the check.

Keep the release client and NuGet user out of repository and shared organisation secrets. Leave the release SQL switch absent or false at both levels. Keep tag creation on hold. This local check cannot disable workflows, change GitHub settings or revoke Azure permissions when it expires. After the rehearsal, turn off new deployments and retain recovery until cleanup is verified. The ordinary audit and all release requirements, including independent review for prereleases, remain unchanged.

### Release audit

For prereleases and stable releases run the full audit.

```sh
python3 -B build/azure_readiness.py
```

The [audit](../../build/azure_readiness.py) makes GitHub REST GET requests only. It checks the public, unarchived `late4dtrain/route66` repository, its immutable owner and repository IDs, default branch and fork status. It inspects repository secret **names**, variable values and, in full mode, the two release environments. It cannot inspect secret contents or prove Azure access. Exit code 1 blocks activation if any check fails or cannot be verified. Disabled activation switches are expected findings during preparation. Exit code 0 covers only the checks performed.

Independently verify all of the following.

- **Branch protection** requires strict `PR and main checks` and `validate` on every PR into `main`, resolved discussions, and protection against force pushes, deletion and bypass. Require independent approval of the latest changes except for a [temporary solo rehearsal](#temporary-solo-rehearsal). Inspect inherited [rulesets](https://docs.github.com/en/rest/repos/rules), exemptions, workflow authors, check sources and [actual run evidence](terraform/README.md#pr-execution-and-the-merge-check). Require approval of outside contributor workflows. Keep the default token read-only and disallow Actions creating or approving PRs.
- **Protected tags** allow only approved administrators to create `v*` tags. Deny moves and deletions. Review the exact merge commit and any path that can modify workflow code. A pushed release tag can spend money and publish publicly.
- **OIDC** requires immutable subjects and the default context or the reviewed `repo,context` template. Compare the actual main and release claims separately against [the approved bindings](federation.md). An environment subject replaces the ref. Review every workflow that could request an ID token in `azure-release`. Keep the test runner and public PRs outside that trust.
- **Release environments** `azure-release` and `nuget` each permit only one selected deployment rule of type tag with pattern `v*` and no branches. Disable administrator bypass. Remove reviewers, timers and custom approval gates for automated releases. Keep `azure-release` free of environment secrets and `nuget` limited to `NUGET_USER`. Review the actual [NuGet policy](../../README.md#one-time-setup), environment variables and potential overrides separately.

## Verify actual runners

Use two concurrent, disposable GitHub-hosted `ubuntu-24.04` jobs. This path requires no paid runner pool, static IP or permanent network deployment. Keep trusted self-hosted machines inaccessible to public PRs. The following diagnostics run inside the corresponding jobs and make no GitHub API calls.

| Job | Command |
|---|---|
| Trusted setup | `python3 -B build/azure_readiness.py --runner setup` |
| Isolated tests | `python3 -B build/azure_readiness.py --runner test` |

Both check the hosted Linux x64 runner context. Test mode also checks local Docker, Linux x64, bridge networking and seccomp. Confirm that the candidate container cannot reach cloud metadata, the Docker socket, runner credentials, other jobs or private networks. Prove capacity for both jobs simultaneously, pinned images, package restore, TLS and the service endpoints.

Standard hosted runner addresses can change. The [handoff](../../build/azure_handoff.py) exchanges per-job keys and an encrypted observation before candidate execution. Both jobs query `api.ipify.org` and `checkip.amazonaws.com` by HTTPS. Both services see the source IP and must agree. Require distinct public IPv4 addresses and stable observations through use. The SQL probes verify the actual client address on the server. A shared address, route change, stale packet or unavailable check fails the attempt. Never broaden the firewall to a range or enable an all-Azure exception. The IP checks supplement Entra authentication. A hosted egress address is neither private nor guaranteed exclusive.

## Stage activation

1. Keep new deployments and tagging disabled while reviewing the [three groups and shared state](terraform/README.md#state-and-prerequisites), providers, [effective grants](access/README.md), [identity inventory](bootstrap/README.md) and [state denials](state-access.md). Require both CI principals to be denied administrator keys and neighbouring state before enabling them. Agree a cleanup owner, budget, alerting and retry limits. Temporary Azure services, traffic, state versions, requests and retained artifacts can incur charges.
2. Prove the [preflight](../../.github/workflows/azure-preflight.yml) on trusted main without Azure access. After approval, enable recovery first. For a supervised manual trial, use **Check recovery** on protected main to verify the empty baseline if schedule delivery is delayed. Verify scheduled delivery and manual destruction separately before releasing. Confirm SQL licence acceptance and enable new deployments for the [manual trial](terraform/README.md#first-authorised-trial). Keep release-specific settings off.
3. Verify real SQL, the full suite, automatic teardown, handoff purge, failure recovery from a different VM and the token reuse deadline. Prove denial of a prior token when a later deployment starts. Reconcile actual costs and service permissions. Keep recovery available for every unresolved attempt.
4. Confirm release-specific environment trust and grant boundaries through an independently authorised nonpublishing check. Prove prerelease and stable gates with publishing disabled. Complete the full audit before accepting tags. Never push a real release tag as a setup test.

On any failure, stop new admissions and follow [interrupted-run recovery](terraform/README.md#migration-and-interrupted-runs). No passing audit alone authorises spending, merging, tagging or publishing.
