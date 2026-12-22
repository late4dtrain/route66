# Phase 9A local validation

**Decision on 18 December 2026.** The local delivery drills reconciled. Keep tuning disabled. The interruption case missed the two-second effect p99 target. Dedicated-host throughput, long-duration memory behaviour, operator sign-off and cloud deployment remain open.

[Local runner and commands](../../build/local-certification.md) · [Per-trial timings](phase9a-runs.csv) · [Private feed inventory](phase9a-packages.csv) · [Certification criteria](../../plan/production-readiness-09-production-certification.md#a4-local-acceptance-criteria)

## Candidate and scope

All end-to-end validation runs used [the Phase 8 merge](https://github.com/late4dtrain/route66/commit/d6df5012095b9d7cc1395ef29ef5d5a4944f5932). The validation branch changes the harness, driver and example monitoring schedule. The product sources, release metadata and deployed infrastructure are unchanged. Each invocation used a fresh feed, service instances, test results and evidence directory. Use the most recent complete run’s package inventory for follow-up checks.

The local machine ran Windows AMD64 with 32 logical processors, .NET SDK 10.0.405 and Python 3.14.4. Docker Engine 29.6.2 reported four CPUs and 3.83 GiB. This was a shared development host. The standalone monitoring diagnostics overlapped other local checks. The validation runner completed integration tests and monitoring before starting the performance trials. None of these timings establish a supported production rate.

| Local combination | Access and workload | Evidence | Scope decision |
|---|---|---|---|
| Direct and Core | In-process dispatch, queries, retries and cancellation | Release suite and isolated Direct consumer | Passed local functional checks |
| RabbitMQ 4.4 and PostgreSQL 17 | Temporary broker user and database login, packed producer and named Inbox subscribers | Seven paired application drills and two independent effects per input | Passed recovery checks |
| RabbitMQ 4.4 | Private broker, one subscriber, 1 KiB events and eight publishers | Short dispatch, soak and overload profiles | Interruption latency missed the objective |
| Service Bus simulator | Local shared access profile, trusted TLS 1.3 on 443 and 5671 | Entity management, filtering, batched commands, answer sessions, ordering, lock expiry and dead-letter retirement | Passed simulator checks only |
| SQL Server 2022 and PostgreSQL 17 | Disposable SQL logins | Inbox, Outbox, EF Core, recovery and saga tests including scoped seeks and provider-specific transaction behaviour | Passed local cases |
| MongoDB 7 | Private loopback replica set, direct connection | Inbox, Outbox, recovery, saga paging, competing writes and cleanup | Passed local cases |
| Azurite 3.37.0 | Ephemeral account key | Table saga identities, paging, timer fencing and replay | Passed saga cases only |
| Prometheus 3.5.0 and Grafana 12.3.2 | Isolated loopback, local notification sink | Real gauges and checks with injected SDK receive errors | Both revised local timing checks passed. External paging unverified |

## Reconciliation

Each validation checked two restores with the same graph, two Release builds, both broker snapshot formats, 35 MIT packages across 25 components, 34 clean consumers and 92 audited targets. No dependency findings were returned. Formatting passed. A diagnostic check found zero changes across 858 files and the existing 29 project references without matching metadata.

The first two validations passed all 2,232 Release tests, including 1,874 component and 358 integration cases. The original verifier checked 11 assemblies and 144 required checks. The checks overlap individual test cases. The second run also passed all 97 Python tests.

The final run passed all 114 Python tests, all 1,874 component tests, and all 2,232 unfiltered Release tests with zero skips. The verifier compared test IDs and theory counts per assembly before crediting the 358 additional cases. All 188 required checks passed, including both session reply policies, the failure response, conflicting repair requests and individual permission and routing variations.

The two review builds had the same package versions, dependency graph and all 5,544 compiled method bodies across 35 libraries. All 35 binaries carried different temporary symbol paths, and their archive hashes differed. Use the archived packages from the final run and verify the [inventory](phase9a-packages.csv) before testing that exact package set elsewhere.

The [paired worker exercise](../../build/CertificationDrill/README.md) reconciled seven inputs to 14 protected effects. Three duplicate receipts were suppressed. One intentionally stale reader rejected its copy. The restored database produced its two expected effects independently. No acknowledged effects were missing.

| Case | Publications | Subscriber acknowledgements | Suppressed duplicates | First (s) | Second (s) | Review (s) | Final (s) |
|---|---:|---:|---:|---:|---:|---:|---:|
| `control` | 1 | 2 | 0 | 2.329 | 2.558 | 2.550 | 2.524 |
| `before-commit` | 1 | 2 | 0 | 1.887 | 1.976 | 2.048 | 1.933 |
| `after-commit` | 1 | 2 | 1 | 1.717 | 1.771 | 1.952 | 1.952 |
| `after-confirm` | 2 | 4 | 2 | 4.120 | 3.991 | 4.115 | 4.199 |
| `upgrade` | 1 | 2 | 0 | 2.546 | 2.370 | 2.654 | 2.518 |
| `new-contract` | 1 | 2 | 0 | 2.345 | 2.270 | 2.576 | 2.607 |
| `backup-rollback` | 1 | 2 | 0 | 5.598 | 5.717 | 5.990 | 6.243 |

Elapsed times include process startup and observation. Crash timing starts at the detected exit. The snapshot used an inactive database on the same PostgreSQL instance. No pre-release schema migration was performed.

The independent test suite verified ordering of the protected endpoint under input 1, 3, 2, 2, receipt retention across key reuse, handler and timer compatibility, fencing, missing bindings, blocked publishers, throwing observers and lock loss. The incident tests checked denied access, metadata inspection, one conditional repair, a lost reply, restart and operation ID reuse across the supported recovery stores. They distinguish acceptance of the repair from delivery.

## Monitoring

The [local stack](../../build/LocalMonitor/README.md) used real Route66 polling, readiness and measurements with a controlled Service Bus SDK processor. Prometheus evaluated the receiver rule, delivered to a local sink and sent the resolution. Grafana loaded the dashboard and queried active intake and the fault signal. The separate simulator tests exercised actual broker delivery.

| Profile | Readiness failed (s) | Firing confirmed (s) | Health restored (s) | Clearance confirmed (s) |
|---|---:|---:|---:|---:|
| First accelerated | 1.011 | 4.800 | 0.051 | 6.868 |
| Second accelerated | 1.017 | 4.056 | 0.289 | 5.088 |
| Review accelerated | 1.011 | 4.553 | 0.291 | 5.084 |
| Final accelerated | 1.011 | 4.545 | 0.288 | 4.835 |
| Default repeat | 60.076 | 147.321 | 0.801 | 179.844 |
| Default archived packages | 60.028 | 139.453 | 8.862 | 180.040 |
| Review before fix, 30 s evaluation | 60.016 | 150.080 | 7.606 | 179.950 |
| Review after fix, 10 s evaluation | 60.059 | 117.346 | 7.339 | 150.001 |
| Review repeat, 10 s evaluation | 60.037 | 124.095 | 2.050 | 150.127 |

The left pair starts at the first receive fault. The right pair starts with the recovery delivery. The accelerated profile uses shorter holds and unchanged rule expressions. The default exercises require readiness to fail within 74 seconds and alert confirmation within 149 seconds. All default exercises use a 15-second scrape, a one-minute firing hold and a two-minute recovery hold.

**Timing exception.** The first separate default exercise exceeded at least one limit. Its original counters were lost. Two subsequent passes left the cause uncertain. Instrumenting readiness, scrapes, rule state, notification receipt and Grafana separately reproduced a miss. The first fault scrape arrived at 44.637 s and Grafana showed the fault at 44.824 s. Readiness turned unhealthy at 60.016 s. Prometheus assigned a logical activation time of 59.844 s but the host first saw the pending rule at 90.023 s.

Prometheus evaluated the firing rule at 149.835 s, already 835 ms late. The local sink received the alert 17 ms later. The host confirmed the whole path at 150.080 s. [Prometheus 3.5.0 advances rule timestamps in whole intervals](https://github.com/prometheus/prometheus/blob/v3.5.0/rules/group.go#L265-L272). The observed lag is consistent with one 30-second evaluation interval. These timings explain the reproduced miss. They cannot establish which limit the original run exceeded.

**Correction.** The [sample rule](../../docs/operations/alerts.yml) for persistent receive failures now evaluates every 10 seconds in its own group. The other nine rules stay at 30 seconds. All ten rule definitions match the original expressions, labels, annotations and holds. The revised schedule leaves 20 seconds within the same 149-second budget for scheduling and delivery. The checker preserves partial timings on failures and still rejects a late result.

The default repeat report SHA-256 is `e3370bcfadf06a9f23ace7b4ce9d830fea15d6232a346cbbe55d0bd7e3f73b32`. The archived package repeat is `3398b3a235020e2eb1f0dd6e17a7befda43c23694f30b2dfee92abefc0fcc5f4`.

The instrumented 30-second evaluation failure report SHA-256 is `7c070fd9e07b500d5cacb11be1c23fa4e1d543f6139b5338fcb2ed2dcf6c9d44`. This was a separate diagnostic on the shared host, outside the complete validation runs.

The revised rule also experienced a delayed evaluation. With a fault scrape at 44.846 s and Grafana confirming at 44.868 s, the logical activation time was 47.107 s and the first observed pending state was 57.296 s. Prometheus evaluated firing at 117.102 s. The sink received the notification at 117.118 s. Confirmation at 117.346 s left 31.654 s of headroom. The 150.001 s clearance is measured separately from the recovery delivery and includes the two-minute hold. The 149 s limit applies to firing. The report SHA-256 is `170cf314a64b2bd09e9b1b02af09107866c7bc110a79a584643c600bdc37a2d6`.

The repeat used the same image IDs, package versions and rule hashes. Prometheus evaluated firing at 124.076 s. The sink received the alert at 124.090 s and full confirmation took 124.095 s, leaving 24.905 s of headroom. Both runs exercised the revised rule with the original holds. This verifies local behaviour under the observed conditions. External notification delivery remains unverified. The repeat report SHA-256 is `62b9f5128a1eb87faf8560233a2f0aafda256a3f7e421d31b91096a8a053bb46`.

## Load and working limits

The [short profile](../README.md#local-certification-profiles) rebuilt one driver against Phase 5 `931bbdd`, Phase 6 `b9d36db` and the candidate. Each validation used 14 trials with 530 measured inputs, 740 confirmed effects and zero duplicate attempts. Receipt profiles have two effect slots. The p99 figures measure scheduled arrival to effect. The seven packed application cases are separate.

| Trial | First p99 (ms) | Second p99 (ms) | Review p99 (ms) | Final p99 (ms) | Final drain (s) |
|---|---:|---:|---:|---:|---:|
| `phase5` | 57.02 | 24.43 | 25.01 | 27.88 | — |
| `phase6` | 31.21 | 49.25 | 26.14 | 25.92 | — |
| `candidate` | 33.15 | 32.84 | 29.46 | 69.44 | — |
| `candidate-soak` | 24.04 | 36.93 | 30.60 | 20.29 | — |
| `overload-none` | 132.29 | 155.41 | 196.87 | 160.73 | 0.000 |
| `overload-restart` | 1541.26 | 1547.10 | 1574.37 | 1542.29 | 0.598 |
| `overload-slow` | 206.09 | 198.46 | 154.60 | 541.22 | 0.510 |
| `overload-interrupt` | 3144.07 | 3133.82 | 3133.55 | 3376.24 | 2.762 |

All four runs used the same load shapes. The table shows effect p99 from intended arrival. Drain measures the remaining time from the end of the burst. The final short soak observed up to 3 broker connections and 2 channels. Both counts were zero after shutdown.

The pilot kept the publisher and consumer alive for five seconds at ten events/s. Diagnostic collections bracketed the traffic. They cannot establish the two-hour median heap criterion. The configured pool was four, in-flight and waiting limits were eight each, and prefetch was four. Broker samples count the provisioning, receiver and publisher connections. These are observations at sample times.

The three-second broker pause deliberately interrupts admission and confirmation. A recovered backlog can coexist with a missed latency objective. Keep the miss in the decision even if a later healthy interval looks good. The slow case holds a PostgreSQL transaction for an extra 100 ms. Worker restart uses a real process replacement. No change to the runtime or its tuning defaults was made.

The final run’s cleanup trials below used synthetic receipts. New records expired during the run, so the total purged can exceed the starting count. Checks protected the foreign owner and retained the pending parent, future child and quarantined batch in the Outbox cases.

| Aged receipts | Initial expired | Purged | Final expired |
|---|---:|---:|---:|
| sqlserver-inbox | 10 | 16 | 4 |
| sqlserver-outbox | 10 | 16 | 4 |
| postgresql-inbox | 10 | 16 | 4 |
| postgresql-outbox | 10 | 15 | 5 |
| mongodb-inbox | 10 | 17 | 3 |
| mongodb-outbox | 10 | 16 | 4 |

## Interruption investigation

The 2,000 ms limit starts at the intended arrival. All nine diagnostic trials used the same Release binary and a fresh, isolated RabbitMQ instance for the series. Each trial used a new client, queue and output directory. All 540 inputs produced a confirmed effect and settled, with no duplicate attempts. The controls ran on the shared host alongside a separate monitoring exercise. No integration suite or competing load test was running.

| Trial | Pause requested (s) | Held (ms) | Send to acknowledgement p99 (ms) | Publisher queue p99 (ms) | Effect p99 (ms) | Late inputs | Already late at send start | Drain (ms) |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 0 | 0 | 126.74 | 1.74 | 169.78 | 0 | 0 | 0 |
| 2 | 1 | 1,000.11 | 1,152.19 | 759.24 | 1,165.82 | 0 | 0 | 409.64 |
| 3 | 3 | 3,000.84 | 3,060.97 | 2,669.94 | 3,071.49 | 19 | 11 | 2,194.93 |
| 4 | 1 | 1,000.19 | 1,085.63 | 682.04 | 1,087.05 | 0 | 0 | 262.40 |
| 5 | 3 | 3,000.08 | 3,150.17 | 2,753.04 | 3,155.05 | 20 | 12 | 2,289.42 |
| 6 | 0 | 0 | 107.09 | 1.20 | 142.38 | 0 | 0 | 0 |
| 7 | 3 | 3,000.18 | 3,079.51 | 2,675.13 | 3,080.64 | 20 | 12 | 2,214.51 |
| 8 | 0 | 0 | 102.27 | 1.99 | 143.43 | 0 | 0 | 0 |
| 9 | 1 | 1,000.62 | 1,018.09 | 626.98 | 1,031.60 | 0 | 0 | 155.80 |

All 59 late inputs overlapped a three-second broker pause. None was late at offer. In each of those trials, eight publisher calls were waiting on confirmation when unpause started. The other 35 late inputs across those trials had already spent over two seconds waiting to start a send. For the slowest input in each trial with a three-second pause, the effect followed the acknowledgement by 0.28–0.60 ms. The queue and send percentiles refer to different inputs and cannot be added together.

At 60 inputs, nearest-rank p99 is the maximum. A single paused broker cannot deliver an event within two seconds if it cannot process the event for three. Keep the recorded miss and tuning disabled. A workload that needs the same limit during an outage needs a delivery path that remains available during the fault. The trials do not establish a general throughput or steady-state latency limit.

To reproduce the diagnostic, use the candidate [driver](../README.md#local-certification-profiles) and the validation `overload-interrupt` arguments in [certify.py](../certify.py). Use 1 KiB events, one subscriber, four workers, eight publishers, pool four, prefetch four, eight in-flight and eight waiting slots, arrival queue 2,048 and a reference rate of ten per second. The one-second stages offer 5, 10 and 20 inputs, then 5 per second for five seconds. At `fault-start`, use the delay order in the table. The zero control acknowledges restoration immediately. Otherwise pause only the disposable broker, wait the stated duration from the successful pause, unpause in a `finally` block, then acknowledge restoration. Keep the standard certification callback fixed at three seconds. The driver's `--fault-seconds` argument does not control the Docker pause.

Diagnostic run `13542e675a5d4a44bfa924e86bd535d6` used driver SHA-256 `355142e8ffab965f22ce2fc8658bd0530640d4e879d6f959cdb5d5bb666b06a4`. All 127 artifacts matched the manifest with SHA-256 `040b1b48dfaa518ff20fb2471c3ac7ce591881c93f69bbf0952da5878f79a5a2`. The diagnostic broker was removed. An earlier bootstrap attempt failed before traffic when the broker could not read its Erlang cookie. The readiness probe now waits for an AMQP response before invoking diagnostics.

## Evidence integrity

The private reports and raw TRX remain under `artifacts/phase9a/<run>/`. The manifest covers the packages, per-assembly and per-scenario results, incident ledger, monitoring report and driver evidence. The manifests were rechecked after cleanup. The runner removed its five service containers and three monitoring containers per completed run. The simulator remained available. Preserve the original manifests separately from this summary.

During review, run `c532262f9ca44464bda5ddfc52923cce` stopped after the full suite. The new component comparison had received stage timing metadata alongside the assembly inventory. All five services were removed. The runner now passes only the validated inventory to the comparison, with a regression test. This incomplete run is excluded from the results tables. Its manifest SHA-256 is `1ad1502ab3c43fe90d9d62c77cbdfefebdac590a52a276f671f33fc519f085bb`.

### First validation · `cc4edf620118484e80fb9cbafc95bfce`

- Harness · `8cb2010ddf67a1bfb7a634aa5df2c3b4067fbeac1eafb02fb6f6d9ade9de1868`
- Graph · `5f4c379cdb442aabcf1064be6fb242793cae1b47114a1e1758e52b8ab5154794`
- hashes.json · `7600e210e1c4bb2194d6d5d291aa0c43940590476963d2ce24812c9bed0702c4`
- report.json · `51c158d6757d6e610343529f4ac0f7ed38f7e698afb884ac2b1f00c7f890924c`
- coverage.json · `356630f84a29086298533762ccfcb538901a26aef6c493c3a8f52186e2ae688e`
- dependency-audit.json · `beeea02d8e052ab4a5376f5cb0f032bcace016a2b8fe45ed929ae8f5a523cc7e`
- performance/performance.json · `8aef1199f074969e63fb4fc401929d61320384b69586935a16356fa4b8985189`
- monitoring/result.json · `599d7149e96e40e839d6dff1d1af0241d9c40e76afd37bef8cc6261d30fc7e1a`
- recovery/ledger.jsonl · `4f2e39bb8a3042c0d836149c78328b90bd0e7764c9e072b0a30de1be0dd0501c`

### Second validation · `f1d97928e89442b2834ee1c1d6322914`

- Harness · `c64f6eacc864147e211ac0d116bfe40dfc01d9aeb74f92f26eb5395689584a87`
- Graph · `5f4c379cdb442aabcf1064be6fb242793cae1b47114a1e1758e52b8ab5154794`
- hashes.json · `c506995c96834460f7542b9dc6686610f421a2e5a0371cd642c219e53cbedf87`
- report.json · `44f81588e7373ec03eff6dfc46143525fecf9f95d15e0be6a69dd71867475089`
- coverage.json · `6cf378c0d5ca536079bd6600ef7d8d4fb4eab867f8a729ec775649ccd9a89d8d`
- dependency-audit.json · `7cf9f24432ee36b6eb19fbeae563e13be99a190f2499e81df6129dd0b884d64e`
- performance/performance.json · `b9c8b003557f1c297de19383820c27751b9dde7ab37d5acc0c6b205d20bee5ac`
- monitoring/result.json · `0fa6d63bdb227211e4bf7898050763215b206238de1aea9fb4ca789924cbe26f`
- recovery/ledger.jsonl · `b68aefd24feb1f98952392094ad1697650b72fe6d6ab443c67d820ada2e036e3`

### Review validation · `0b3d800c867e40579473ac27faa936ae`

This revision added per-stage alert timing, the receive rule schedule change, raw latency reconciliation, stronger worker and shutdown checks, and per-assembly component comparisons. All 113 Python tests and 147 coverage checks passed. The 3,000.59 ms broker hold produced 18 late inputs, including ten already late at publisher handoff. The worst effect took 3,133.55 ms, including 3,128.13 ms to acknowledgement from send start. The burst drained in 2.366 seconds. An independent recheck of the same TRX also passed the expanded set of 188 checks.

- Harness · `1a9d4fd7e221d840809706e5774ef79d20b79f4af6c1b8b22f188e9cd11efefc`
- Graph · `5f4c379cdb442aabcf1064be6fb242793cae1b47114a1e1758e52b8ab5154794`
- hashes.json · `db9ce90904d8392f8c40f49787cc75a38c32317a97b4603ccc6005ee88aa3b19`
- report.json · `4a6ddca8920841e3dcbebdcf96132b7b0c738007e44503b9f7761874b5aa4a62`
- coverage.json · `a640abf6cabe675745f1c051858d859a509524159691da2a60583c754a21f045`
- dependency-audit.json · `4d83a18c9e74302cb4e60f25d94fce2f1ff614d747d6706243188824e1d6bf51`
- performance/performance.json · `6a92dcb3421713c9fcc8992bbc8953173596a64a873f8f5db4aa296c7f7dd882`
- monitoring/result.json · `3f3114127cb6258ec0ccbe68ded15bb926ed9f65ea0417b6c1f16e967a92ed24`
- recovery/ledger.jsonl · `b03a2bc3e90f95509098f244ac53f492815d605b69f73814d2cfb4348060bb41`

### Final validation · `6d1ec806832c491e92c314bd8ee7e357`

The final harness required each parameterised scenario to pass its specified variations. All 202 artifacts matched the manifest. Independent checks recalculated the latency percentiles from raw deliveries and verified resource bounds across all 14 trials. The broker was paused for 3000.43 ms. Of 60 inputs, 22 exceeded two seconds, including 13 already late at send start. For the slowest input, the sender observed confirmation 3368.72 ms after send start. The signed effect time minus confirmation time was 0.12 ms.

- Harness · `c76dad1c7df9017e9ab7d507f3eb67c92573a5e8f8deb28c487ffddec58a8ecd`
- Graph · `5f4c379cdb442aabcf1064be6fb242793cae1b47114a1e1758e52b8ab5154794`
- hashes.json · `dd6b832a29073f5e3779520a790f1d693f64baf95ac7acf2d642c494d951695a`
- report.json · `c20af9119fdc2f02e5ea13410ee64c43bda176d37d1b697539a03fe93077eeec`
- coverage.json · `bc65989fe952ceb409b082eabfbdb9a9bd62452dc27553219af4cdc389876415`
- dependency-audit.json · `e2b399528276afebdd739e7703f08f1845aed811e1e59aa7b6d5971a6e5dbf6e`
- performance/performance.json · `8091364ce76ce06ca861a1b569a4202ca8ed8d70639c7affd3afec9d32339f50`
- monitoring/result.json · `19d88293a834c591985dcc6840a1f2a9589030cb682ff8d767449f2fea6bdae8`
- recovery/ledger.jsonl · `67db12d8cad98958837cde81f48b7d00124bb8e3fc3438561b6b1a3b6da0046e`

### PR review checks

The review found that a Docker CLI timeout or process startup error during removal could leave later containers unchecked. The cleanup loops now attempt all containers for the run and check the label again before accepting success. Both regression tests reproduced the failure before the fix. After the fix all 116 Python tests passed, and rechecking the final run’s TRX confirmed all 188 coverage checks. A separate live check removed two disposable service containers and completed the accelerated monitoring exercise with no remaining monitoring containers. These focused checks leave the full validation manifest above unchanged.

## Outstanding decisions

- The release owner and operator still need to agree on the deployment-specific service objectives, recovery and retention budgets, and supported combinations. The drills required zero lost and zero duplicate protected effects.
- The [extended restart scenario](../README.md#local-certification-profiles) stops the sole consumer for ten seconds. Expect that configuration to miss the two-second effect p99 target. This prediction follows from the scheduled downtime. The extended profile has yet to run.
- Reserve a dedicated host before running the rotating comparisons and identical-binary controls, three sequential 7,200-second soaks, and sustained overload and drain exercises. Measure the two 15-minute windows independently per process. No sustainable capacity, memory-growth or leak conclusion follows from the short profile.
- Keep real Azure infrastructure, managed identities, live broker and storage evidence and teardown in [9B](../../plan/production-readiness-09-production-certification.md#pr-9b-real-azure-certification). These checks do not authorise publishing or deployment.
