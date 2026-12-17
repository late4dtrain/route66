# Route66 load driver

Build the non-packable .NET 10 console app from the repository root. The default command stays in one process and uses Direct. Run from the same machine and a local disk for every comparison. Clocks use the host's monotonic `Stopwatch`. Keep the raw files on that host.

```sh
dotnet build perf/Route66.Perf -c Release
dotnet test perf/Route66.Perf.Tests -c Release
dotnet run --project perf/Route66.Perf -c Release --no-build -- --count 500 --rate 100 --warmup 100 --subscribers 3
```

An external run needs **disposable infrastructure**, the explicit `--external` switch and the corresponding private environment variables from [Running the tests](../README.md#running-the-tests). Provide the broker version or emulator image tag with `--broker-version`. Never pass credentials as driver arguments. The parent publishes and starts a child per consumer replica. The first child provisions randomly named queues and an exchange or topic. Workers share each logical subscription and receipt owner. The parent stops these children and removes only this run's generated entities and store table or collection, including on failed runs. If the process is forcibly stopped or cleanup fails, inspect the recorded run ID on the disposable service and remove residual resources before repeating.

## Workloads

Run these commands in PowerShell after the build. Substitute the actual service versions. Record the source commit with `--revision` for archive builds. With a Git checkout the assembly informational versions include the build revision. Record uncommitted changes alongside the results.

```powershell
$driver = 'perf/Route66.Perf/bin/Release/net10.0/Route66.Perf.dll'
$rabbit = @('--external', '--transport', 'rabbitmq', '--broker-version', '4.4')
$bus = @('--external', '--transport', 'servicebus', '--broker-version', 'emulator')
dotnet $driver @rabbit --command --payload 1024 --count 500 --rate 100
dotnet $driver @bus --subscribers 3 --payload 65536 --count 100 --rate 25
dotnet $driver @rabbit --profile scaling --replicas 2 --workers 4 --hot --pool 4 --inflight 8 --prefetch 8
dotnet $driver @bus --ordered --hot --batch 8 --workers 4 --warmup 100
dotnet $driver @bus --batch 2 --batch-bytes 1024 --payload 65536 --count 2
```

* **Dispatch** defaults to one subscriber, events, 200 inputs and 100 arrivals/s. Repeat at 1,024 and 65,536 ASCII data bytes plus envelope overhead with one command handler, one event subscriber and three subscribers. The final example should fail preflight with zero effects. A required RabbitMQ route protects event publications.
* **Scaling** sweeps `--replicas` 1, 2 and 4 against `--workers` 1, 4 and 16 per endpoint. Compare `--keys 32` with `--hot` for a single key. The seed defaults to 66. `--ordered` requires one publisher. For Service Bus it selects sessions. For RabbitMQ use one replica and one worker. Direct controls publisher concurrency via `--publishers`, default 8. Ordering gaps fail ordered runs.
* **Publisher options** default to single-item calls and library defaults. Select `--pool` on RabbitMQ, `--prefetch` on either broker, or `--batch` 2 to 100 and `--batch-bytes` for explicit limits. Set `--inflight` to enable capacity control. Then vary `--queue-limit` (64), `--admission-ms` (5000) and the optional pair `--rate-limit` and `--burst`. `--timeout` limits each send in seconds (30). `--drain` bounds the wait for outcomes (60 or 300 for overload). Report broker retries, client limits, server tier and CPU and memory limits with the measurements.

The driver queues integer indexes for scheduled calls. Its default queue holds about one second at the requested rate, between 64 and 8,192 calls. A full driver queue reports `DriverFull` without calling the library. For an intentionally longer burst or dependency interruption, choose `--arrival-queue` between 1 and 65,536 calls. Use the same value across paired runs. This changes only driver buffering. Total latency still starts at the planned arrival, including any time spent waiting. Keep the library's separate `--queue-limit` bounded.

For ordered runs warm-up uses distinct message IDs on the same keys and the measured sequence continues from the last warm-up item. For a short Service Bus session trial, keep the number of keys within the active session budget or allow a drain period long enough for idle session turnover. Try `--ordered --keys 4 --workers 4`. A single worker holding an idle session can delay a different key even when the broker acknowledged every publish.

### Persistence and maintenance

```powershell
foreach ($receipt in 'none','inbox','outbox','saga') {
    dotnet $driver --profile persistence --receipt $receipt --count 200 --rate 50
}
dotnet $driver @rabbit --profile persistence --receipt outbox --store postgresql --count 500 --rate 50
dotnet $driver --external --profile persistence --receipt saga --store azure_tables
dotnet $driver --external --profile cleanup --receipt inbox --store sqlserver --expired 500 --page-size 25 --pages 4 --count 500 --rate 50
```

Compare the unprotected path with Inbox, Outbox and one start-and-finish saga per input. Each handler sends two local commands into separate ledger slots. The broker carries the incoming message. The ledger tracks observable effects independently of provider transactions. A saga uses one event endpoint. Repeat with `--store sqlserver`, `postgresql` or `mongodb`. MongoDB receipt transactions need a replica set and use the `route66perf` database. Azure Tables supports sagas only. The default `memory` store is local to a single process. The provider creates its normal schema and indexes. Capture actual query plans separately if comparing index changes.

Cleanup seeds real completed receipts before the worker starts and waits for the one-second retention to elapse. Compare Inbox and Outbox with `--pages 0` for single-page cleanup and `--pages 4` for catch-up. The worker sweeps once per second. The example targets 100 removals per second against 50 arrivals per second. Check the initial and successive expired counts in `work.jsonl`, together with delivery and quarantine outcomes. After shutdown the driver verifies a foreign owner's receipt and, with Outbox, a pending parent and its future child. Keep the short test retention isolated from production data.

### Recovery and soak

```powershell
dotnet $driver @rabbit --profile overload --rate 100 --duration 60 --fault restart --fault-seconds 10
dotnet $driver @rabbit --profile overload --rate 100 --duration 3 --fault pause --fault-seconds 1
dotnet $driver @rabbit --profile overload --rate 50 --receipt inbox --store postgresql --fault slow --slow-ms 100
dotnet $driver @rabbit --profile soak --rate 10 --duration 7200 --inflight 16 --pool 4 --warmup 100
```

Find a sustainable input rate by increasing `--rate` until p99 exceeds your budget or backlog grows. Use the last stable rate for overload. With the default 60-second stage, offer half rate, full rate and double rate for one minute each. Then sustain half rate for five minutes. One-second stages give an eight-second pilot. Half rates round down to at least one arrival per second. Faults begin at the double-rate boundary.

* `restart` forcibly stops only the first child, then starts its replacement. Use an external store for receipt recovery. Allow for leases and broker lock expiry.
* `pause` pauses all receivers through their lifecycle and resumes them. `slow` adds a delay for the affected inputs inside the handler, holding a receipt transaction open. This simulates slow work. Measure database-specific latency separately.
* `interrupt` writes `fault-start` under the run directory. With a **dedicated disposable broker only**, interrupt that broker from a separate control session, restore it after the requested interval and create an empty `broker-restored` file there when healthy. The driver waits up to the fault interval plus drain timeout. It never controls Docker. Keep failed reports and compare unknown sends, missing confirmations and the time to finish pre-recovery effects. The driver makes no automatic retries for uncertain producer outcomes.
* Soak samples each process once per second. At two hours the summary compares median reported heap after GC during minutes 2–17 with the last 15 minutes. It requires 90% sample coverage. `fullCollectionsInBothWindows` tells you whether each window saw a change in the generation-2 collection count. Without a full collection the sampled heap can include unreachable objects in older generations. Inspect connection attempts, resident memory, active callbacks and the final in-use and queued counters. Use broker telemetry for simultaneous open connection and channel counts.

## Diagnosing memory and latency

See the [Phase 6 review results](results/review.md) for paired timings and retained heap measurements on RabbitMQ.

Use the same driver, warm-up, rate and measured count on each revision. The ordinary driver leaves collection timing to .NET. Add `--heap-check` for a separate diagnostic on healthy processes. It requires warm-up and excludes fault injection. After warm-up and again after drain, the producer requests a blocking full collection in each process, waits for pending finalizers and collects again with compaction. Clients, providers and ledgers are still live. These checkpoints sit outside timed traffic. Never force collections in the production library.

```powershell
dotnet $driver @rabbit --heap-check --warmup 1500 --count 72000 --rate 100 --workers 4 --publishers 8 --arrival-queue 4096
```

Compare `resources.*.heapChecks` in `summary.json` by process. Each pair includes the collection index, retained bytes (heap size less fragmentation) and cumulative allocated bytes. Subtract the two allocated-byte counters and divide by measured inputs to estimate allocation per input. Retained bytes include the SDK and test harness. A shorter equal-count control tests growth with message count. The two-hour soak also tests time-dependent retention.

Read `latencyMs.effect` first. It includes work waiting for its planned arrival group, the publisher queue and delivery. Use the same input IDs in `deliveries.jsonl` to locate delays. The distributions of individual stages cannot be added or subtracted to obtain end-to-end p99.

| Distribution | Measurement |
|---|---|
| `offerDelay` | Intended arrival to offer, including batch formation and scheduler delay. |
| `publisherQueue` | Offer to the start of a publisher call. Includes time waiting for a previous call to finish. |
| `driverDelay` | Intended arrival to the start of a publisher call. |
| `sendToAcknowledgement` | Publisher call start to the successful broker operation span ending. Includes admission, encoding and any channel wait. |
| `sendToEffect` | Publisher call start to the last expected effect timestamp for each subscriber. |
| `brokerAcknowledgement`, `effect`, `settlement` | Intended arrival to the corresponding observed outcome. |

A long publisher queue can result from slower broker calls. Check the send durations and the number of available publishers before increasing queue sizes. For a control, repeat the identical baseline binary and compare the spread with the proposed tolerance. Keep unrelated loads off the broker and host during paired runs.

## Comparing revisions

Compile the same driver against an extracted Phase 5 `src` directory. Keep output trees separate. From PowerShell, set `$oldSource` to that absolute path and `$oldCommit` to its verified Git SHA.

```powershell
dotnet build perf/Route66.Perf -c Release --artifacts-path artifacts/before -p:Route66Baseline=true "-p:Route66Source=$oldSource"
dotnet build perf/Route66.Perf -c Release --artifacts-path artifacts/after
python -B perf/compare.py --baseline artifacts/before/bin/Route66.Perf/release/Route66.Perf.dll --candidate artifacts/after/bin/Route66.Perf/release/Route66.Perf.dll --baseline-revision $oldCommit --revision (git rev-parse HEAD) --budget-ms 500 --tuning "--pool 4" -- @rabbit --count 10000 --rate 500 --workers 4
```

Choose the hardware, rate, budget and tolerances before testing. The comparison rotates baseline, tuning disabled and tuning enabled over three rounds. Each run warms up 100 inputs through the same clients and consumers with separate message identities. It stops on a delivery failure and returns nonzero for a missed performance gate. The summary tests 5% disabled tolerance, a 10% increase in observed throughput or 10% CPU reduction, and tuned p99 against the chosen budget. A rate-limited run alone cannot establish sustainable capacity. Repeat at multiple rates, inspect the distribution and retest noisy results on dedicated hardware.

## Reading the files

Results default to `artifacts/perf/<run-id>`. Use `--output` for another parent directory. Status 0 means all expected measured effects reconciled and the requested ordering held. Status 1 signals an incomplete or failed run. Status 2 signals a driver or argument failure. Preserve failed runs.

| File | Meaning |
| --- | --- |
| `summary.json` | Configuration, versions, resources, counts, latency percentiles, last observed work sample and cleanup errors. A null measurement means unavailable. |
| `manifest.jsonl`, `ledger.bin` | The precomputed identities, subscriber counts and expected slots map to fixed write-through file offsets. A cross-process mutex serializes updates and counts repeated attempts without applying an effect twice. The disk and mutex may limit throughput. |
| `deliveries.jsonl` | Measured inputs per subscriber. Timestamps are monotonic ticks using the recorded frequency. Zero indicates missing data. `Offered` marks the scheduled group reaching the driver queue. `Started` marks publisher handoff. `AdmissionMs` comes from the library meter when enabled. `Acknowledged` marks a successful publisher operation end per RabbitMQ message or contiguous Service Bus SDK group. `Ended` is the call return, an upper bound for individual confirmations in a batch. `Settled` marks the local successful settlement span end. Direct has no broker settlement. |
| `*.jsonl`, `*.metrics.json`, `*.resources.json` | Per-process samples, aggregate instrument counts, sums, maxima and lifetime CPU. Cumulative socket attempts include reconnects. The worker killed by a restart can leave incomplete samples. |

Arrival deadlines are independent of completion. A bounded driver queue reports `DriverFull` separately. Batches wait for the last intended arrival in the group. End-to-end latencies start at each intended arrival and include that wait. Percentiles use observed timestamps only. Count all timeouts, indeterminate sends and failed deliveries separately. The summary divides distinct slots by elapsed time through the last effect and measures CPU from the end of warm-up through drain. A restart invalidates aggregate CPU. Inputs are capped at two million measured messages, with fixed-size arrays and a 48-byte ledger row per input and subscriber. Keep enough disk space for both JSONL files and the ledger.
