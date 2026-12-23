# Phase 9B · Live Azure tests on GitHub Free

**Target** — Creating a protected version tag is the release request. The pipeline decides whether to publish automatically. No person approves a normal run, issues its grants, confirms teardown or unlocks NuGet. Keep ordinary PR and main CI offline, with an optional non-publishing live rehearsal on main.

**Status** — Local ACI implementation under review. Live verification remains open. This plan grants no permissions and authorises no spending or publication.

## What is reused

| Item | Lifetime and isolation |
|---|---|
| Existing private `terraform-state` container | Reuse the existing account and container. Each attempt gets `route66/<lowercase-subscription-id>/ci-<run-id>-<attempt>.tfstate`. Keep the conditional reservation, completion records, lineage and token expiry evidence. Never store application test data here or clear the shared container. |
| Administrator state | Use separate Terraform filenames under `route66-admin/<subscription-id>/` in the same private container. Verify CI cannot read, list, lease or modify them. No dedicated operator group, account, container or approval files. |
| Trusted identities | Configure purpose-specific identities and federation once. Access tokens are short-lived. Serialize runs and prevent reuse while a previous test token is valid. |
| PR and main | Keep both [offline container jobs](../build/local-certification.md), including the separate Azure SQL compatibility image, on standard GitHub runners without Azure access. |
| Azure Container Instances (ACI) | One disposable Linux group per live attempt with SQL Server 2022, PostgreSQL 17, MongoDB 7 as a single-node replica set, RabbitMQ 4.4 and a test process. No persistent volumes. |
| Native Azure resources | Fresh Standard Service Bus namespace and Standard LRS StorageV2 account for Tables. Keep the state account separate. Destroy the test services and ACI group after every attempt. |

## Name temporary resources by release

Use the validated version tag for readability and a deployment-specific suffix for uniqueness. A second attempt for the same version must get new targets. A recovery job must resolve the original targets even when running from main.

| Resource | Example for `v0.0.1-pre.1` |
|---|---|
| Service Bus namespace | `route66-sb-v0-0-1-pre-1-39d54d06c625b24dab49` |
| ACI group | `route66-aci-v0-0-1-pre-1-39d54d06c625b24dab49` |
| Temporary Table Storage account | `r66t39d54d06c625b24dab49` |
| Azure resource tag | `release=v0.0.1-pre.1` on each taggable temporary resource. Preserve run, revision, creation and expiry tags. |

The suffix above uses synthetic inputs. Follow [Azure's resource naming limits](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/resource-name-rules). Service Bus permits 50 characters. A storage account permits only 24 lowercase letters and digits. Keep the existing state account, state container, CI state key format, identity group and test group.

- [x] Accept a release name only from the verified tag using [release_version](../build/release.py). Keep its exact spelling including `v` in the private record and Azure tag. For a manual rehearsal use `manual`. Reject an unrepresentable tag before provisioning. Never use arbitrary workflow input as a name.
- [x] Derive the label by lowercasing the tag, collapsing each sequence of dots and hyphens to one hyphen, taking at most 18 characters and trimming trailing hyphens. Compute the common suffix as the first 20 lowercase hex characters of SHA-256 over UTF-8 `late4dtrain/route66:<lowercase-subscription-id>:<original-deployment-id>:<exact-tag-or-manual>`. Using the original tag keeps shortened or normalised labels distinct. Do not change the NuGet version. The release gate limits tags to 180 characters to leave space for package IDs and file extensions. The Azure naming functions also enforce the 256-character Azure tag value limit.
- [x] Save the exact tag or manual marker, naming scheme, original attempt and resource IDs before apply. Recompute and compare against the trusted run record during cleanup. Reject collisions and unowned targets. Never infer ownership from a name, tag or prefix alone. Drain previous deployments under their original rules before changing schemes.
- [ ] Update [Terraform](../deploy/azure/terraform/main.tf), ACI target calculations, [plan validation](../build/azure_plan.py), [scope checks](../build/azure_scope.py), [token targets](../build/live_identity.py), tests and runbooks in one change. Keep exact endpoint validation in the [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus.Tests/Fixtures/ServiceBusTestSettings.cs), [SQL](../src/Testing/SqlTestDatabase.cs) and [Table](../src/Late4dTrain.Route66.Sagas.Tests/Fixtures/AzureTableTestSettings.cs) fixtures. Test stable and prerelease tags, long and mixed-case labels, equivalent slugs, invalid input, manual runs, retries and recovery from another ref against common Terraform and Python examples.

## Release decision

```text
protected version tag
  → validate version, tag target, PR evidence and main CI
  → reserve one deployment and verify identity reuse is safe
  → provision → run full live suite → always clean up and verify
  → require tests + teardown + artifact purge on this exact attempt
  → pack, verify the shared version and package inventory, recheck evidence
  → NuGet Trusted Publishing
```

Every prerequisite must succeed. A failure, cancellation, missing job, skipped required suite, stale result or unverified cleanup denies publication. A successful cleanup cannot turn a failed test into a pass. A fresh release attempt reruns the live gate, including for prereleases. PRs, pushes to main, schedules and manual tests never publish. Normal code-review policy remains separate from this automated release decision.

## Execution boundary

Use a [multi-container Linux group](https://learn.microsoft.com/en-us/azure/container-instances/container-instances-container-groups) with localhost communication, no inbound ports or public DNS and no attached Azure identity. Keep Azure SDK tests on an isolated standard GitHub runner with the existing short-lived Service Bus and Tables credentials. Keep deployment, state, cleanup and publishing privileges away from both test processes. No SQL firewall, runner IP discovery, AKS, paid runner pool or permanent registry is required by this design.

## 1. One-time setup outside CI

- [ ] Review the actual Azure permissions, network exposure and spending limits before activation. An administrator uses an independent trusted checkout to prepare the fixed identity inventory. Keep the proof app unchanged. No per-run interactive Azure login, credential exchange by a human or administrator approval. Retain an emergency owner for incidents.
- [ ] Keep the verified immutable main trust for manual runs and scheduled recovery. Use a separate release app and a dedicated GitHub [environment](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments) named `azure-release`. Public repositories can use environments on GitHub Free. Restrict it to a **tag** rule `v*` with no branches, no reviewer or wait timer and no bypass. Protect tag creation and prohibit updates and deletion. Check these restrictions independently before enabling access. Leave `nuget` and its publishing identity separate.
- [ ] Preflight the actual [immutable environment subject](https://docs.github.com/en/actions/reference/security/oidc) without Azure grants or publishing. Bind one exact issuer, audience and observed subject to the release app and appropriate release identities. Avoid wildcard Entra trust and per-tag credential creation. Attach the environment to the actual privileged jobs, including tag cleanup. Keep main jobs on their original subject. Do not change repository-wide OIDC settings.
- [ ] Environment subjects replace the ref in `sub`. Any eligible workflow using that environment can request an assertion. Protect workflow writers and restrict deployment sources. Validate the exact tag, creation event, strict version, object and peeled SHA, repository and owner IDs, trusted workflow, run, attempt, hosted runner and tested main revision separately. Reject moved, deleted, forced, stale or unauthorised refs. Do not grant Azure access to the test VM via GitHub OIDC. Give it only the short-lived test tokens it needs.
- [ ] Adapt [access](../deploy/azure/access/README.md), [bootstrap](../deploy/azure/bootstrap/README.md) and [federation](../build/entra_federation.py) to establish a reviewed baseline once. Keep its administrative state and change authority outside Actions. CI gets the exact disposable-resource actions and [conditioned state prefix](../deploy/azure/state-access.md) only. No role-assignment writes, credential or identity administration, owner rights, service key access, subscription-wide grants or access to administrator state.
- [ ] Retain the Service Bus management, messaging and Tables identities. Review the minimum workload-group ACI create, read and delete operations plus scoped blob transfer permissions. Verify provider registration separately. After old deployments are drained, retire SQL-specific grants and federation through a separately approved administrator change. Scope necessary Service Bus and Tables data permissions to the dedicated disposable group, which must contain no unrelated resources. Verify the minimum custom rights. [Service Bus Data Owner](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/integration#azure-service-bus-data-owner) also carries management actions. Do not hand broad management rights to the candidate. Prove delivery cannot administer entities and the test job cannot access state.
- [ ] This changes the security model. Some narrow permissions persist across runs instead of being created and revoked each time. Freeze the group for exclusive use, review the exact principal-to-role mapping and verify effective scope and unexpected grants before admission. Require explicit approval of the change before applying it. If least privilege or isolation cannot be proven, stop. Do not compensate by giving CI broad RBAC rights.

## 2. Make identity reuse safe before spending

Deleting a database clears its data. It does not invalidate an access token. A token for the same service and identity could work on a new resource under the same permission scope.

A new manual dispatch of Integration tests on protected main may overlap previous manual grants after verified teardown and purge for every unexpired attempt. This accepts the risk that an unexpired copied token can reach a subsequent disposable manual workload. The exception never applies to a tag, an outstanding release grant or a rerun. Keep all guard records.

**Example.** Suppose `v0.0.1-pre.1` finishes and deletes its Azure resources at 10:15. Its last test token expires at 11:00. With an illustrative five-minute safety margin the earliest new deployment would be 11:05. The first release can publish as soon as all its own gates pass. A new `v0.0.1-pre.2`, a full retry of the same tag or a manual live rehearsal using the same identities must respect that deadline. Ordinary tests within the first deployment, PR and main CI, cleanup, recovery and publishing do not wait for it. The implementation reserves a ten-minute issuance window, two hours of maximum token lifetime and five minutes of clock margin. It rejects grants beyond that bound. It prints a UTC retry time before provisioning and never shortens the reservation, even when individual tokens expire earlier.

- [ ] Share one deployment lock and reuse check across manual, tag, rerun, standalone and recovery paths. Before creating a new workload, require the previous inventory to be empty and the previous token lifetime to have elapsed unless the manual exception above applies. Check both the state and real Azure inventory. Distinguish first use from missing or tampered evidence.
- [ ] Validate the tenant, principal, client, audience and role against the audited issuance context. Use the OAuth response lifetime without decoding opaque Azure data tokens. Verify the encrypted handoff binding in [live_identity.py](../build/live_identity.py). Before issuing any candidate token reserve a conservative upper bound for expiry plus clock skew in the locked record. Before handing off anything, persist at least the latest expiry plus the margin across every issued token. Extend before renewal. Never shorten the bound during cleanup, cancellation, retries or record rotation. No raw token goes into state.
- [ ] Preserve the bound independently from the per-deployment Terraform resources. Verify versioned, conditional updates, continuity and readback. Reject missing, rolled-back or inconsistent records. If the bound is uncertain, require the full maximum lifetime plus skew after verified cessation of issuance, or stop for incident recovery. Reusing another principal with the same inherited access does not fix overlap.
- [ ] Tear down immediately. Outside the manual exception, wait without holding paid Azure resources or fail before provisioning with a safe retry time. The completed release can proceed after verified cleanup and durable proof that the next deployment is blocked until safe. Test a cancelled run and a back-to-back release. An earlier token must fail against the next release deployment.

## 3. Implement the ACI test group

Run Service Bus and Tables on the isolated test runner concurrently with ACI after the guarded handoff. Require independent results, bounded artifact deletion verification and teardown after both paths finish. Report only fixed launcher stage and project labels before deleting ACI.

- [ ] In Terraform and the Python plan, target and recovery validators replace the logical server, database and firewall rules with the exact ACI group. Remove SQL administrator, SQL access-token, address discovery and managed SQL feature switches from the new workflow. Preserve recovery for existing records until all previous attempts are clean. Disable admission during cutover.
- [ ] Check the configured region (initially UK South), [ACI quotas and image constraints](https://learn.microsoft.com/en-us/azure/container-instances/container-instances-quotas), Linux x64 image availability, licence terms, memory and CPU requests, scratch space and image pull limits before spending. Pin all images by digest. Validate the SQL Server image starts under ACI restrictions. Block rollout on incompatibility.
- [ ] Build the exact reviewed commit on GitHub. Transfer uses an immutable SDK image and a short-lived read-only download of a hashed test bundle in a private blob in the temporary account. First prove narrowly scoped, keyless transfer and result retrieval without widening account access. Keep signed URLs out of Terraform plans, state, logs and artifacts. If this requires additional rights, stop for review. Never publish an image or package as a side effect of a rehearsal.
- [ ] Generate unique disposable service credentials per attempt. Use secure runtime injection outside Terraform state. Bind clients to loopback on distinct ports. Require SQL query and fresh database, transactional PostgreSQL query, writable MongoDB primary with transactions and RabbitMQ AMQP handshake. Bound startup and abort immediately on a failed container or failed provisioning.
- [ ] Run the provider tests inside the group. Run real Service Bus and Table Storage suites on GitHub with explicit endpoint and identity checks. Inventory shared theories and cross-provider cases before splitting. Require every expected case exactly as specified for the candidate, including Direct, SQLite and in-memory coverage. Block cutover if a combined case cannot run securely. Keep the offline Azure SQL compatibility inventory distinct. This release scope excludes managed Azure SQL authentication, firewall and service behaviour.
- [ ] Require fresh, sanitised TRX evidence tied to SHA, run, attempt, bundle digest and provider plus the test process exit code. Use a short-lived write capability for one fresh result blob only, with no list, overwrite, state or account-key rights. Validate results independently on GitHub. Treat missing, stale, truncated, duplicate, unexpected or skipped mandatory rows as failure. Purge temporary transfers.

## 4. Automate teardown and publication

- [ ] Set [restart policy](https://learn.microsoft.com/en-us/azure/container-instances/container-instances-restart-policy) to `Never`. Monitor the test container directly. Long-running database and broker processes can outlive it. Delete the group immediately when tests finish or time out. Never wait for all services to exit by themselves.
- [ ] Always clean up on success, partial creation, failed handoff, timeout or cancellation. Verify ownership using the original deployment record, reconcile partial state and independently confirm empty Azure workload inventory and Terraform state. Verify the reusable baseline, expiry record and artifact purge. Preserve the existing state container and both permanent groups.
- [ ] Keep recovery on protected main for interrupted runs. Refuse unknown targets, surface outstanding costs, alert the owner and block publication and new attempts until clean. Keep recovery available while any resources may remain. Do not provision in a scheduled check.
- [ ] Apply the same mandatory live gate to every prerelease and stable release. Require the exact candidate, both test inventories, teardown and purge before NuGet. Manual rehearsals cannot publish.

## Verification, acceptance and rollback

- [ ] Update workflows, composite actions, fixture selection, release checks, evidence validators and runbooks together. Run Terraform formatting and offline validation, Python tests, package checks and both ordinary container jobs. Test mismatched targets, extra permissions, leaked secrets, failed pulls, readiness failures, missing results, failed provisioning, stale evidence and interrupted cleanup.
- [ ] With separate permission and budget approval, rehearse on protected main. Record elapsed time, consumption, exact coverage and independent teardown evidence. Verify cancellation and recovery before enabling releases. If any check fails, disable live admission and publishing, recover owned resources and retain sanitised evidence. Never fall back to emulator results.

## Cost boundary

Use one disposable group per attempt with explicit CPU, memory, startup, test and cleanup limits. Estimate [ACI charges](https://azure.microsoft.com/en-us/pricing/details/container-instances/) for the whole group through shutdown plus Service Bus, storage, transfers and retries before approval. Do not assume the earlier SQL budget covers ACI. No automatic paid retry. A timeout cannot cap costs if cleanup fails.
