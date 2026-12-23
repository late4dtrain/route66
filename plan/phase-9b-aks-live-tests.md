# Phase 9B decision on temporary AKS for live tests

**Status** — Deferred. The [standard GitHub runner plan](phase-9b-standard-github-runners.md) is the selected direction. The comparisons below describe [PR #64 at 8e88f6a](https://github.com/late4dtrain/route66/tree/8e88f6a3c0721741cd43841b5b295175763cc92c) before the proposed change. Retain the hybrid test suite. This assessment grants no permissions and authorises no spending, release, workflow dispatch or infrastructure change.

## Objective and decision

Simplify the live certification setup for a public repository on GitHub Free. Measure the work that an operator must perform, the number of trusted execution environments and the time and cost from admission through verified cleanup. Keep the [Phase 9B coverage and release rules](phase-9b-temporary-azure-pr-tests.md).

| Design | What changes | What remains | Decision |
|---|---|---|---|
| Current hybrid | The test runner starts the four database and broker containers locally. Terraform creates real Azure SQL, Service Bus and Table Storage. | Trusted setup and isolated test runner pools, two approved SQL egress addresses, independent operator, state controls and teardown. | Keep as the baseline. The live path has yet to be exercised. |
| AKS for three services | PostgreSQL, MongoDB and RabbitMQ move into a cluster. The test runner needs private connectivity to them. | Both runner pools, every workflow job, Docker for the SDK and SQL Server, the token exchange and both SQL access paths. | Reject for simplification. It removes no jobs and adds cluster provisioning, access and recovery. |
| AKS for all candidate execution | A trusted controller starts isolated Kubernetes Jobs for the three test stages. The full stage also owns the four local services. | Trusted setup runner, independent operator, restricted Azure access, approved SQL networking, verification and teardown. | The only AKS option worth prototyping here. It could remove the separate test runner pool, at the cost of a new cluster lifecycle. |

### Evidence

- [The live launcher](../.github/scripts/run_live_tests.py) calls [one service initializer](../.github/scripts/local_services.py) during the full suite. It also builds and runs an isolated SDK for Service Bus administration and a separate Azure SQL inventory. The SQL Server inventory must still execute. The existing [Terraform root](../deploy/azure/terraform/main.tf) provisions a logical server and database with Entra-only authentication.
- The [component and container run](https://github.com/late4dtrain/route66/actions/runs/51284898292) recorded about 232 seconds for the full container job and 157 seconds for the Azure SQL container job, measured from the first to the last job log timestamp. These parallel PR timings include build and test work. They establish neither the cost of starting three services nor a live Azure benchmark.
- [Bootstrap access](../.github/scripts/azure_access.py) reads the private operator attestation before workload creation. An AKS cluster created by that operation cannot supply the initial network path. The trusted operator and controller must retain access after cluster failure or deletion.
- [The infrastructure validator](../.github/scripts/azure_plan.py) permits six specific resources. [Deployment recovery](../.github/scripts/azure_deployment.py) pins root files, a 780-second Terraform command limit and a two-hour deployment lifetime. [The handoff](../.github/scripts/azure_handoff.py) waits up to 420 seconds for a recipient and 1,500 seconds for an envelope. Replacing the recipient or adding resources requires explicit validation and failure tests.
- AKS manages a [separate node resource group](https://learn.microsoft.com/en-us/azure/aks/faq#why-are-two-resource-groups-created-with-aks) containing billable infrastructure. The [Free tier](https://azure.microsoft.com/en-us/pricing/details/kubernetes-service/) still charges for underlying resources. The current setup cannot verify disappearance of that group or prove cleanup of dependent network resources.

## Managed runners before a cluster trial

If the obstacle is obtaining two reliable SQL network paths, evaluate managed runners first. This keeps the tested Docker launcher and avoids operating a new Kubernetes cluster. It does require a decision on the GitHub plan and ongoing network costs.

| Option | Practical fit for Route66 |
|---|---|
| Current GitHub Free | Retain hosted PR and main jobs. They provide no guaranteed single outbound address. Keep the live gate closed while the required runner controls and network paths are unavailable. |
| [GitHub Team with Azure private networking](https://docs.github.com/en/organizations/managing-organization-settings/about-azure-private-networking-for-github-hosted-runners-in-your-organization) | Evaluate two isolated Linux x64 [larger runner pools](https://docs.github.com/en/actions/concepts/runners/larger-runners) with one concurrent job per pool for a single live run. Runner NICs use dynamic addresses. Control outbound identity in Azure. |
| [Enterprise Cloud with GitHub static ranges](https://docs.github.com/en/actions/how-tos/manage-runners/larger-runners/manage-larger-runners#creating-static-ip-addresses-for-larger-runners) | A pool shares an address range. It does not guarantee the exact individual IP per role expected by the existing SQL rules. A static range alone does not provide private access to operator storage. |
| [Azure Managed DevOps Pools](https://learn.microsoft.com/en-us/azure/devops/managed-devops-pools/overview?view=azure-devops) | Hosts Azure Pipelines agents. This would introduce a second pipeline system and require a new trusted entry point and evidence flow. |

### Which jobs consume managed minutes

| Execution environment | Work in PR #64 |
|---|---|
| Standard GitHub-hosted runners | PR and main builds, unit and container tests, offline Terraform validation, synthetic preflight, admission, GitHub artifact purge, release evidence checks, packaging and NuGet publication. Keep Azure access out of automatic PR jobs. |
| Restricted setup pool | Live Terraform plan, apply and provision, trusted SQL preparation, destroy, partial cleanup and scheduled recovery. These jobs need the trusted network path. |
| Restricted test pool | The live candidate job, including container services and the separate real Azure SQL inventory. No Azure administration or GitHub OIDC issuance. |

GitHub [meters larger runner execution](https://docs.github.com/en/actions/concepts/runners/larger-runners#billing) per job-minute, including time spent waiting inside a running job. An unused pool has no runner-minute charge. The [current jobs](../.github/workflows/integration-tests.yml) run concurrently while exchanging short-lived access. Count the duration on both runners, even during a single elapsed minute.

The [recovery schedule](../.github/workflows/terraform-azure-destroy.yml) requests two sweeps per hour when enabled. That is 48 scheduled opportunities per day or 1,440 in 30 days, before any release runs. Each sweep invokes [the setup workflow](../.github/workflows/azure-terraform.yml). The [sweeper](../.github/scripts/azure_deployment.py) checks for unrecorded resources and leftover access even with no active state record. Budget for this, measure the actual duration and keep independent recovery working through failures. Do not skip recovery based solely on a missing GitHub run or state key.

Estimate monthly cost using the plan subscription, active minutes for each pool at its selected size, network resource hours, usage and temporary test resources. Keep ordinary [public repository standard runner compute](https://docs.github.com/en/billing/concepts/product-billing/github-actions) separate. Verify the current allowances and storage charges before approval.

### Decision checklist for a managed pool trial

1. **Prove isolation first.** Review [runner group restrictions](https://docs.github.com/en/actions/how-tos/manage-runners/larger-runners/control-access) on the proposed plan. Verify that only the reviewed workflow files at authorised refs can schedule these pools. Test rejection of an unapproved PR workflow using the same labels before granting access. If this cannot be enforced for the public repository, leave the pools disconnected. Never grant access based on labels or repository name alone.
2. **Separate the roles.** Use distinct runner groups, network configurations and subnets. The setup pool needs HTTPS access to the operator account's private Blob endpoint with private DNS and access only to approved attestations. The test pool gets neither a route to that account nor provisioning credentials. Keep operator administration outside both pools. Prove denied cross-pool access and an independent cleanup path.
3. **Choose one SQL design.** For compatibility with the current firewall checks, give each subnet a dedicated [Azure NAT Gateway](https://learn.microsoft.com/en-us/azure/nat-gateway/nat-overview) with one static public IP. Verify the actual SQL-observed source across fresh runners. Review alternate routes and service endpoints. If SQL observes a different source, stop. A separate [private SQL endpoint design](https://learn.microsoft.com/en-us/azure/azure-sql/database/private-endpoint-overview?view=azuresql) could retire both public SQL rules after changes to Terraform, plan validation, identity checks, DNS, recovery and tests. Explicitly disable public SQL access in that design.
4. **Price the full month before approval.** Confirm regional availability, subnet capacity, runner image compatibility and the required Docker and firewall operations. Include subscriptions, runner minutes, reserved IPs, [NAT Gateway hours](https://azure.microsoft.com/en-us/pricing/details/azure-nat-gateway/), [private endpoint hours](https://azure.microsoft.com/en-us/pricing/details/private-link/), DNS and traffic. Networking can accrue charges between releases. Keep runner connectivity independent of temporary test infrastructure for recovery.
5. **Trial separately.** Authorise the network and costs before creation. Verify cold starts, routing, denied access, timeouts, cancellation and cleanup. Keep the two live runner variables unset until controls have passed. Re-run the [readiness checks](../deploy/azure/readiness.md) and manual rehearsal before any release. Decommission unused connectivity after recovery is verified if the trial is rejected.

## Scope of a whole-job trial

Keep PR and main checks entirely on disposable hosted runners. Do not attach a privileged cluster or a self-hosted runner to public PRs. Limit the initial experiment to a separate local branch and offline tests. Any future paid trial must be manually admitted from reviewed, protected main, use an exact SHA and have publication disabled. Leave both release paths unchanged until the trial meets the acceptance criteria.

### Proposed order

The current workflow starts `provision` and `live` concurrently so the recipient can exchange an encryption key before setup finishes. A whole-job trial would move candidate execution into the cluster and put submission and result collection under the trusted setup controller. That could retire the dedicated `live` runner and the GitHub artifact exchange. Keep the independent cleanup and result gates. Do not remove the handoff until there is a verified way to deliver each short-lived token to exactly one stage and purge it on failure.

1. **Admit and reserve.** Check repository identity, trusted ref, independently approved revision, run ID and attempt, original expiry, operator attestation, recovery path, quota and spend ceiling. Abort before allocating anything if prerequisites are incomplete.
2. **Provision.** The trusted setup path applies a narrowly reviewed plan. It verifies the cluster, node group and network before staging candidate code. The operator separately authorises runtime grants. Do not run a candidate Terraform file or Kubernetes manifest.
3. **Execute.** A trusted controller submits three separate, sequential Kubernetes Jobs. Each receives only immutable inputs and the minimum short-lived data access for its stage. The controller runs outside the disposable cluster and never executes candidate code.
4. **Verify.** A trusted verifier checks complete, fresh, bounded results for the exact run and attempt, then reports a sanitised verdict. Treat outputs as untrusted. A successful Pod exit code alone cannot attest coverage.
5. **Revoke and destroy.** Stop submissions and isolate workloads. Revoke runtime access, purge temporary transfers, destroy only verified resources and recheck Azure inventory independently. A failed test still requires cleanup. A failed cleanup always blocks certification.

### Day-zero technical decisions

| Area | Trial design and dependency |
|---|---|
| Compute | Compare a temporary AKS Standard configuration with explicit bounded pools against the existing baseline. Control pool sizes, image versions and maximum node count. Separate system and candidate workloads. Choose Linux x64 node size from observed peak .NET, SQL Server, broker and database demand and available regional quota. No Spot eviction or unbounded scaling in certification. |
| Network | [Private AKS API](https://learn.microsoft.com/en-us/azure/aks/private-clusters), Entra authentication and no local admin credentials. Use a reviewed non-overlapping subnet, Azure CNI Overlay and enforced default-deny policies. Verify setup and recovery routing, DNS and outbound dependencies independently. No public database, broker or Kubernetes service endpoints. Use a separately approved static test egress address and verify the actual SQL source, or design [private SQL access](https://learn.microsoft.com/en-us/azure/azure-sql/database/private-endpoint-overview?view=azuresql) and explicitly disable public SQL access. No runner-discovered firewall entries. |
| Trust | Retain separate operator, provisioner, control-plane, kubelet and runtime identities. The controller needs only proven namespace operations. Block candidate access to metadata, the Kubernetes API, operator records, Terraform state and other stages. Avoid Run Command, admin kubeconfig, cluster-wide role grants and GitHub runner registration inside the cluster. |
| Code and tokens | Transfer the exact source and pinned toolchain by verified digest. Build without cloud tokens. Keep audience-specific, short-lived tokens unique to each stage and out of manifests, GitHub logs, environment dumps and Terraform state. Disable service account token automount. Replacing the encrypted handoff needs a separate threat review. [AKS Workload Identity](https://learn.microsoft.com/en-us/azure/aks/workload-identity-overview) uses a different issuer and renewable access, so do not assume the GitHub trust covers a Pod. |
| Isolation | Use restricted, unprivileged Jobs with explicit deadlines, zero automatic retries, bounded CPU, memory and ephemeral storage, and no host mounts, Docker socket, privileged containers or shared writable caches. Use private, ephemeral service workloads for the full stage. Preserve MongoDB replica set transactions, PostgreSQL readiness, RabbitMQ connectivity and SQL Server licence and database setup. Confirm image compatibility with enforced restrictions before any trial. |
| Data and logging | Avoid persistent volumes. Bind each result to the input digest, stage, attempt and UTC start time. Collect only bounded reports through a dedicated channel. Reject stale, missing, duplicate, malformed or extra reports. Keep runtime tokens away from report collectors. Collect timing, resource counts and redacted failures. Set retention and approve monitoring charges before enabling diagnostics. |
| Lifecycle | Require approved image sources and a supported pinned cluster version. Record resource IDs, region, creation and expiry before further mutations. Use a dedicated new infrastructure schema and known recovery path for the trial. Preserve recovery of existing deployments. No group-wide delete, wildcard role or ownership by prefix alone. |

## Implementation checklist if the whole-job trial is approved

- [ ] **Baseline and dry run.** Capture the current operator steps, runner prerequisites, time per stage, cleanup time and billed usage in an approved trial. Prototype only with synthetic inputs until permissions and costs have been reviewed. Confirm whether a trusted controller and independent cleanup path can reach the private endpoints. Stop if they cannot.
- [ ] **Controller and templates.** Introduce a small trusted launcher under `build/` and fixed, versioned templates under `deploy/azure/`. Accept only typed, validated run parameters. Ensure a PR cannot choose a manifest, service account, image, secret name or network. Keep the existing launcher for comparison. Use an isolated local Kubernetes test environment first. No workflow switch in the prototype.
- [ ] **Test equivalence.** Reuse [the existing verifier](../.github/scripts/verify_azure_test_results.py), [SQL inventory](../.github/scripts/container_sql.py) and [stage validation](../.github/scripts/run_live_tests.py). Compare the exact discovery and executed-test inventories, including Service Bus setup isolation, the unfiltered Release suite with four services and real Service Bus and Tables, then the separate real Azure SQL cases. Fail on unexpected skips, substitutions or missing stages.
- [ ] **Terraform and recovery.** Extend the exact plan, [scope](../.github/scripts/azure_scope.py), state, import, inventory and recovery controls together. Keep the existing six-resource validation intact for non-AKS deployments. Add explicit cluster, identity, subnet, DNS, outbound and node-group ownership checks. Prove a partial apply can be recovered from the original trusted revision. Reject unexpected resources and stop on incomplete inventory.
- [ ] **Access review.** Document each additional ARM action, resource scope, principal, data action and revocation path in [access](../deploy/azure/access/README.md) and [bootstrap](../deploy/azure/bootstrap/README.md). Explicitly verify who owns the managed node group and how any delegated permissions are removed. Preserve the prefix-only state grant and private operator boundary. No automatic role escalation.
- [ ] **Independent non-publishing trial.** Only after approval, use a trusted custom action to invoke the controller from a manual main-only workflow. Keep credentials entirely outside the candidate. Validate identity, readiness, private paths, execution, results, revocation and resource absence. Review cost and time before repeating.
- [ ] **Adoption or rollback.** Only after the criteria below pass, update [integration orchestration](../.github/workflows/integration-tests.yml), [readiness](../.github/scripts/azure_readiness.py), [release checks](../.github/workflows/release.yml), documentation and tests together. Remove the old test runner requirement only once the new path replaces its work. Keep recovery enabled for existing deployments. Do not silently fall back on a failed release run.

## Verification and failure drills

### Offline checks

1. Run `python -B -m unittest discover -s .github/scripts -p "test_*.py"` and `python -B .github/scripts/release.py check`. Require cases for altered manifests, wrong deployment IDs, extra Kubernetes privileges, incomplete results and failed removal.
2. Run `terraform fmt -check -recursive deploy/azure`. In each modified root, initialise with `-backend=false -lockfile=readonly`, run `terraform validate`, and use mock providers only for `terraform test`. Never pass real backend inputs to these tests.
3. Validate generated resources against a pinned Kubernetes schema. On an isolated local disposable cluster, test the network policy and service account restrictions with synthetic data and no Azure identity. Confirm the controller cannot select another run's Pods or consume reports after expiry.
4. Prove the experiment cannot dispatch from a PR, affect main's container checks or publish anything. Recheck the existing full, Azure SQL and package tests before changing the production workflow.

### Failure cases

| Injected failure | Required result |
|---|---|
| Fork, untrusted ref, changed SHA, stale attempt, expired approval or missing network | No cluster creation, credentials or release. |
| Quota exhaustion, subnet collision, identity propagation delay, image pull failure or Pod scheduling timeout | Bounded wait within the original deadline. Cancel incomplete Jobs and recover verified partial creation. |
| Candidate tries metadata, a sibling stage, the API server or the operator account | Denial proven from the test boundary. No administrative token or network route. |
| MongoDB has no primary, SQL login fails or RabbitMQ is unreachable | Fail the affected stage with a sanitised error. No substitution or skipped suite. |
| Controller cancellation, node loss, failed upload, edited TRX, stale evidence or replay | Fail the verdict, retain the original deployment record and trigger independent recovery. |
| Managed node group, disks, network resources, role assignments or identity objects remain after destroy | Block release and new runs until independently reconciled. Do not delete an unverified resource. |
| Workflow rerun after a failed or cancelled trial | Require new admission and fresh evidence for every stage. An earlier pass cannot unlock publishing. |

Run the repository Python regression suite, offline Terraform formatting, validation and mock tests. Add local manifest validation and an isolated cluster test. No mocked result demonstrates real cloud permission boundaries. Before any switch, test cancellation during creation, during execution and during deletion, including a recovery run with the cluster unavailable.

## Acceptance and open decisions

Compare equivalent approved runs against the same revision, region, inventories and cold-start conditions. Record provisioning, queueing, stage execution, revocation and verified deletion separately. Include fixed costs for private connectivity, registry, runner time, nodes, storage, DNS and monitoring. State unknown amounts explicitly.

Adopt only if the extra test runner pool is removed, operator interventions decrease, end-to-end time and total cost stay within an approved budget, no additional broad standing access is needed, coverage is unchanged and every failure drill proves cleanup. A smaller workflow file alone does not meet the objective.

An independent reviewer, a trusted setup and recovery network path, an approved quota and spending ceiling, and a decision on credential delivery are still needed. Until then use the existing container workflow and leave live activation disabled.
