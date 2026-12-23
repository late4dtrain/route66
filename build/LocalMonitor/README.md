# Local monitoring exercise

The [local certification runner](../../.github/scripts/certify_local.py) invokes [local_monitor.py](../../.github/scripts/local_monitor.py) after packing the candidate into a private feed. The monitoring host builds against those packages in a fresh directory and checks every restored Route66 package hash against the feed. Use Linux containers. Docker starts the host with networking disabled and shares its loopback interface with Prometheus and Grafana. No ports are published. The runner removes containers carrying the exercise's unique label on success, failure or interruption.

The [SDK double](Receiver.cs) injects three receive errors into a running `ServiceBusReceiveLoop`. The actual Route66 polling service, health checks and meter run throughout. Prometheus scrapes the receiver gauges and evaluates [the rules](../../docs/operations/alerts.yml). Grafana loads [the dashboard](../../docs/operations/dashboard.json) with the local data source selected. The host retrieves panel 2 and evaluates both queries through Grafana's data source proxy. The receiver must stay active while readiness fails and the fault gauge rises. One delivered event must execute once and complete once. Two fresh observations, healthy readiness, the cleared gauge and an inactive rule establish recovery.

The host accepts Prometheus firing and resolved notifications on a local Alertmanager-compatible endpoint. This covers notification delivery to the test sink. External paging, managed monitoring and real Azure connectivity remain outside this exercise. Separate simulator tests cover the message broker.

| Setting | Accelerated | Dedicated host |
|---|---|---|
| Receiver poll interval | 250 ms | 10 s with jitter |
| Error duration and recovery grace | 500 ms each | 30 s each |
| Scrape and receive failure evaluation intervals | 1 s each | 15 s and 10 s |
| Other rules’ evaluation interval | 1 s | 30 s |
| Persistent receive fault hold | 3 s | 1 min |
| Recovery hold | 4 s | 2 min |

The accelerated profile preserves the alert expressions. The dedicated-host profile uses the checked-in rules byte for byte. See the [timing assumptions](../../docs/operations.md#distinguish-idle-intake-from-a-failed-receive-path). The [review evidence](../../perf/results/phase9a.md#monitoring) retains the missed timing from the previous 30-second interval. Only the persistent receive failure rule now uses a 10-second evaluation interval. Its expression, firing and recovery holds, routing and acceptance limits are unchanged.

The default run fails if readiness takes more than 74 seconds or alert confirmation takes more than 149 seconds. The host keeps observing long enough to identify a late stage. An observation timeout or a missed bound writes the profile, failed stage and available validated timings to `monitoring/timing-failure.json`. A later successful exercise does not invalidate the earlier miss.

Find the timings, image IDs, package versions and input hashes under `monitoring/result.json` in the run's evidence directory. Times are cumulative milliseconds from the first injected error or the recovery delivery. Readiness, rule state and dashboard checks run independently. The host polls every 250 ms plus request time. The scrape and sink record arrival directly, so a notification can precede the first observed firing state.

| Observation | From first error | From recovery delivery |
|---|---|---|
| Readiness changes | `detectionMs` | `recoveryMs` |
| First scrape with changed gauge | `faultScrapedMs` | `clearScrapedMs` |
| Grafana queries confirm fault state and active intake | `dashboardFaultMs` | `dashboardClearMs` |
| Rule state observed via Prometheus | `rulePendingMs`, `ruleFiringMs` | `ruleInactiveMs` |
| Notification received | `notificationMs` | `resolutionMs` |
| All checks confirmed | `firingMs` | `clearedMs` |

Compare the observed pending time with `ruleActiveAtMs`, the logical evaluation time Prometheus assigns to the alert. A large gap can indicate delayed rule evaluation. `firingEvaluationMs` comes from the rule's `lastEvaluation` when first observed firing. Compare it with `notificationMs` to check local delivery delay. These two Prometheus timestamps use the shared wall clock. The other timings use elapsed time.
