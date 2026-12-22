# Phase 6 review measurements

[Original trials](README.md) · [driver](../README.md) · [sizing guide](../tuning.md)

## Where the latency accumulated

The original end-to-end metric starts at the scheduled arrival. A slow send can occupy one of eight publishers and delay many later calls. The [33 original paired and control runs](latency-investigation.csv) include 1,151 effects that took over two seconds. Of those, 1,023 (89%) had already waited two seconds by the time a publisher started the call. The independent soak at 10 messages/s ran in another process on a different local broker container. Its call latency also rose in the worst intervals.

| Original run | End-to-end p99 | Arrival to send p99 | Send to effect p99 | Concurrent soak send duration p99 |
|---|---:|---:|---:|---:|
| Phase 5 control at 100/s, round 1 A | 2,749 ms | 2,650 ms | 367 ms | 154 ms |
| Phase 6 disabled at 100/s, round 2 | 2,714 ms | 2,625 ms | 334 ms | 134 ms |
| Pool at 150/s, round 2 | 3,189 ms | 3,134 ms | 288 ms | 177 ms |

The control with the same Phase 5 binary in round 1 B had p99 of 29 ms, and the concurrent soak send duration p99 was 9 ms. This is evidence of shared slowdown and queueing. It does not isolate the host, broker, file system or scheduler as a single cause. Each trial includes concurrent soak calls scheduled between its first arrival and last effect on the shared host clock. The soak's p99 send duration and the trial's end-to-end p99 had a Spearman rank correlation of 0.93 across all 33 trials. Each percentile comes from per-input durations. Adding stage percentiles would give a misleading total.

## Matched rerun

The [review trials](review-runs.csv) used the same .NET 10 Release driver for both the Phase 5 merge `931bbdd` and the reviewed working tree. The host and Docker Desktop limits match the [original method](README.md#method). No other Route66 load or test suite ran during these paired tests. The broker was a disposable RabbitMQ 4.4 container. The driver used 3,000 inputs, 100 warm-up messages, 1 KiB data, eight publishers, four workers, one event subscriber and a driver queue of 2,048 scheduled calls. Only the tuned variant enabled a pool of four. Labels give round and variant. Results include all 54,000 measured inputs.

| Inputs/s | Variant | Median effects/s | Median CPU ms/effect | Median p99 | Slowest p99 |
|---:|---|---:|---:|---:|---:|
| 100 | Phase 5 | 99.99 | 2.255 | 400 ms | 597 ms |
| 100 | Phase 6 disabled | 99.98 | 2.302 | 349 ms | 386 ms |
| 100 | Phase 6 pooled | 100.00 | 1.734 | 285 ms | 1,996 ms |
| 150 | Phase 5 | 149.94 | 1.875 | 474 ms | 3,063 ms |
| 150 | Phase 6 disabled | 149.89 | 2.161 | 638 ms | 771 ms |
| 150 | Phase 6 pooled | 149.98 | 1.604 | 24 ms | 25 ms |

All effects reconciled. Pooling reduced median application CPU per effect by 23.1% at 100/s and 14.4% at 150/s. At 100/s all proposed paired gates passed, with only 4 ms of margin in the slowest pooled run. At 150/s the disabled median p99 exceeded the 5% tolerance by a wide margin (+34.8% against Phase 5). The corresponding Phase 5 p99 ranged from 40 to 3,063 ms. The original and reviewed comparisons missed the disabled gate at different rates. The result remains open for a dedicated host.

The new timestamps separate planned arrival, offer to the driver queue, publisher start and broker acknowledgement. In the slowest 100/s pooled trial, offer delay p99 was 16 ms, queue wait p99 was 1,903 ms and send-to-acknowledgement p99 was 212 ms. A smaller queue can turn delays into explicit rejections. Keep the original end-to-end budget and check all outcome counts.

## Memory diagnostics

The [original two-hour soak](README.md#two-hour-rabbitmq-soak) showed a 49.8% increase in median consumer heap. The samples use the last GC's heap size less fragmentation. A partial collection can leave unreachable objects in older generations. Neither original comparison window observed a generation-2 collection.

The [heap measurements](review-heaps.csv) compare the same processes, with the clients, provider and ledger still alive, after warm-up and after all measured effects settled. The driver's optional `--heap-check` collects all generations, waits for finalizers and compacts at these two checkpoints only. No forced collection occurs during timed traffic or in the library. This checks managed retention across the driver, SDK and library together. It does not attribute allocations to individual types or measure native retention.

### Equal message count

Each 12-minute run used 72,000 inputs at 100/s after 1,500 warm-up messages. The driver queue held 4,096 calls. The tuned variant used four pooled channels, prefetch four, eight in-flight slots and eight waiting slots. The Phase 5 control ran alongside development work. Use these runs to compare memory at equal message counts. The 1,000-message pilot in the export checks the diagnostic itself.

All 216,000 measured effects settled once. The last passive sample in the table comes from the one-second timer before the final heap check. The percentage compares the two full collections. The CSV also includes the median sample over the first and last three minutes of each 12-minute trial.

| Consumer | After warm-up | Last passive sample | After drain | Retained change | Allocated per input |
|---|---:|---:|---:|---:|---:|
| Phase 5 | 988,704 B | 1,343,616 B | 977,608 B | −1.12% | 14,637 B |
| Phase 6 disabled | 967,264 B | 1,289,424 B | 965,160 B | −0.22% | 14,669 B |
| Phase 6 tuned | 959,920 B | 1,372,560 B | 1,006,032 B | +4.80% | 14,580 B |

The consumer sampled a larger heap on Phase 5 as well as Phase 6. None of the three consumers observed a full collection during the measured interval. After the full collections the retained deltas were much smaller. The data gives no evidence of a leak large enough to explain the original 49.8% rise over the same number of messages. The original run had no equivalent checkpoints, so its retained size cannot be reconstructed.

The producer allocated about 20.4 KB per input with pooling and admission enabled, against 34.2 KB on Phase 5. The counters include warm-up rentals. The tuned run created and retired four channels and returned all eight permits. No calls were left in the admission queue.

## Decision

Keep the features opt-in. The equal-count runs can detect retention that scales with message count. They do not test two hours of elapsed time. The original two-hour consumer heap criterion and the disabled p99 tolerance remain open. Before changing any defaults, repeat the paired timings on a dedicated host with broker and disk telemetry, and run the two-hour comparison with the same warm-up and full collection checkpoints on each revision.

To reproduce the memory check, use the [driver commands](../README.md#diagnosing-memory-and-latency) for each revision. Add `--pool 4 --inflight 8 --queue-limit 8 --prefetch 4` for the tuned case. For a time-based comparison, replace `--count 72000 --rate 100 --arrival-queue 4096` with `--profile soak --duration 7200 --rate 10 --arrival-queue 64` and keep the other options identical across builds.
