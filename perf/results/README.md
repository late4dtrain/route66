# Local Phase 6 results

Measured on 17 December 2026. [Reproduction instructions](../README.md) · [Sizing guidance](../tuning.md) · [Sanitised run data](runs.csv)

Across 209 recorded trials, 193 reconciled. The other 16 include seven cases of a full driver queue, two intentional oversize cases, two early session timeouts and five trials with explicit overload rejections. The original trials missed the proposed latency and consumer heap targets. Keep the new options disabled by default.

The [Phase 6 review](review.md) follows up on these misses with a breakdown of the original latencies, new paired runs and full collection measurements on both revisions. The tables below preserve the original results.

## Method

The commit links in these reports use the equivalent revisions after repository history cleanup. The measured sources and recorded results are unchanged.

The baseline is [Phase 5 at `931bbdd`](https://github.com/late4dtrain/route66/commit/931bbdd181127617d808c099f80ceae3fb0a1c04). The candidate is the uncommitted Phase 6 tree on that base. The project revision printed by the SDK for a working tree is its parent commit. Use the variant column to distinguish the builds. Each paired comparison used identical driver sources compiled against the respective libraries. The driver gained same-process warm-up, per-publish timing and an adjustable arrival queue during development. Earlier pilot data remains in the export.

- The Windows host reported an i9-13980HX, 32 logical processors, 68,375,617,536 bytes available to .NET and .NET 10.0.16. Docker Desktop had four CPUs and 4,106,866,688 bytes of memory. This host was shared with development, testing and the low-rate soak.
- Workers ran in separate local processes for the brokers. Timestamps used a shared 10 MHz monotonic clock. Direct was the in-process control. Route66 tracing sampled all spans with no export. The driver used seed 66, a write-through file for the test ledger, isolated destinations and generated store names. The ledger serialises writes across replicas and can itself limit throughput.
- Test services were RabbitMQ 4.4 Alpine, the local TLS Service Bus simulator, PostgreSQL 17, SQL Server 2022 CU27, MongoDB 7 as a replica set and Azurite 3.37.0. The simulator checks local SDK behaviour only. The providers used their normal indexes. No indexes or schemas changed.
- Driver package versions were RabbitMQ.Client 7.2.2, Azure.Messaging.ServiceBus 7.18.2, Microsoft.Data.SqlClient 5.2.3, Npgsql 8.0.9, MongoDB.Driver 3.13.0 and Azure.Data.Tables 12.13.0. Send deadlines were 30 seconds. The normal drain limit was 60 seconds, shortened to 5–25 seconds for small matrix cases and extended to 300 seconds for overload trials.
- A distinct effect is a filled ledger slot for one producer, input ID, subscriber and output position. CPU includes producer and consumer processes only. Latency starts at scheduled arrival and includes driver queueing. The `sessioncheck` and `sessions` follow-ups also tested 90- and 30-second drain limits. A reported percentile describes the effects actually observed. Read it alongside the attempted, rejected, missing and unsettled counts. The CPU and latency gates apply to matched comparisons, never to an incomplete run.

## Interpreting the CSV

`main`, `candidate` and `pool` are cold-process pilots. `warm` uses 100 same-process warm-up inputs and the default arrival queue. A variant such as `2-disabled` means the second round on the candidate with tuning disabled. The `noise` control used the same Phase 5 binary for both sets. The `repeat` and `low` comparisons use the same variant naming as `warm`. Other groups use the candidate. The queue column counts waiting calls in the driver. It is independent of publisher admission. `DriverFull` inputs never reached the router. Blank columns indicate an unavailable or inapplicable measurement. The run column is a shortened random identifier. No payloads, per-message IDs or connection settings are included.

`reconciled` records whether the run completed with all expected effects and settlements and, when ordered, no sequence gaps. A value of zero includes intentional preflight failures and tests that could not keep up. Gaps on unordered workloads can reflect parallel processing. `channelPeak` and `channelEnd` are the maximum and final outstanding pool rentals. Connection attempts count socket opens, including provisioning. They do not measure peak simultaneous connections.

## Matched dispatch comparisons

The target set before measurement was one RabbitMQ event subscriber, four workers, 1 KiB of data, eight publishers, a pool of four and a two-second p99 budget. The control and disabled variant used a new confirmed channel per publish. Both comparison rates used 3,000 measured inputs per run, 100 warm-ups with separate IDs on the same clients and a driver queue of 2,048 scheduled call indexes. Order rotated over three rounds. This is the `repeat` group. Each row gives the median of three runs. Every measured input was accepted and settled.

| Inputs/s | Variant | Effects/s | Application CPU ms/effect | Median p99 ms | Slowest run p99 ms |
|---:|---|---:|---:|---:|---:|
| 100 | Phase 5 | 99.99 | 2.349 | 338 | 434 |
| 100 | Phase 6 disabled | 99.99 | 2.427 | 462 | 2,714 |
| 100 | Pool of four | 99.99 | 1.734 | 64 | 484 |
| 150 | Phase 5 | 149.94 | 2.031 | 745 | 891 |
| 150 | Phase 6 disabled | 149.92 | 2.130 | 29 | 599 |
| 150 | Pool of four | 149.97 | 1.719 | 807 | 3,189 |

Pooling reduced median application CPU per effect against Phase 5 by **26.2%** at 100/s and **15.4%** at 150/s. The offered rate capped throughput. **Neither comparison passed every proposed gate.** Disabled throughput stayed within 5% at both rates, but disabled median p99 rose by 36.5% at 100/s. At 150/s one pooled run exceeded the two-second budget. The same version at 150/s ranged from 23 to 3,189 ms p99 across three runs.

The slowest pooled run had 555 effects above two seconds, 540 of which had already spent over two seconds waiting in the driver. The p99 from start of the send call to observed acknowledgement was 281 ms. The corresponding slow disabled run had 287 effects above two seconds and 236 above two seconds before a call started. These figures identify queueing during slow periods. They cannot isolate the root cause on a shared host. Keep the defaults and repeat with dedicated resources and broker-side measurements.

Earlier tests with the shorter driver queue are retained. The 1,200-input warm comparison at 150/s missed the disabled p99 tolerance and the 300/s comparison stopped when the disabled driver rejected 457 arrivals. Three cold Direct controls at 1,000/s gave median rates of 994.35/s on Phase 5 and 994.77/s on the candidate. Their median p99 values were 16.60 and 16.83 ms. Cold tests include client startup costs.

### Follow-up controls

To check environmental variation, six runs used **the identical Phase 5 binary** at 100 inputs/s, three each in the `A` and `B` sets of the `noise` group. With 3,000 inputs per run, 100 warm-up messages and the same 2,048-call driver queue, all 18,000 reconciled. P99 ranged from 29 to 2,749 ms and the two median p99 values were 545 and 69 ms. This control cannot distinguish a 5% change.

A separate lower-rate comparison (`low`) used the same 3,000-input protocol at 50/s. The measured median throughput was 50 effects/s in all three variants. Median p99 was 251 ms on Phase 5, 192 ms with tuning disabled and 181 ms with the pool. The slowest tuned p99 was 1,334 ms. CPU per effect fell from 2.583 to 2.073 ms with pooling, a 19.8% saving. This point passed the proposed thresholds. It does not offset the higher-rate misses.

## Delivery and scaling

All 18 dispatch cases completed. Each transport processed 120 commands, 120 events to one subscriber and 120 events to three subscribers at each of two payload sizes, for 1,200 distinct effects per transport. The broker runs used batches of four and prefetch eight. With 40 scheduled inputs/s, the first input of each full batch waits 75 ms for the fourth even before publication. The Direct control used individual calls.

| Transport | 1 KiB p99 range | 64 KiB p99 range |
|---|---:|---:|
| Direct | 16–28 ms | 16–17 ms |
| RabbitMQ | 94–102 ms | 99–112 ms |
| Service Bus simulator | 104–112 ms | 111–116 ms |

Both intentional `oversize` cases failed before publication. Each tried two 64 KiB items with a 1 KiB encoded limit, yielding zero confirmations and zero effects. Unit tests also exercise the Service Bus empty-batch limit and ambiguous failures. The live RabbitMQ test checks mandatory returns and successful reuse after restoring a binding.

### Session troubleshooting

The original ordered Service Bus driver created a separate warm-up session. With one receiver and a 15-second drain deadline one trial timed out in warm-up. Another confirmed 200 measured sends but recorded **zero settled effects before timeout**. Those runs are retained as failures. Reproducing the hot key with 90 seconds for drain delivered all 200 in order, with a p99 near 60 seconds. This isolated an idle-session wait. The corrected driver gives warm-up inputs separate IDs and continues their sequences on the same sessions.

The `sessions` group tests Service Bus with one, four and 32 keys and matching session concurrency. Each run delivered 200/200 in order at 40 inputs/s, with p99 between 105 and 109 ms. RabbitMQ uses one receiving worker for ordered delivery. Allow enough concurrent session capacity or time for turnover when many independent keys share a processor.

### Replica sweep

All 36 trials at 80 inputs/s reconciled 240 effects per trial. Each row summarises six cases with 1, 4 or 16 workers per replica, each with a single hot key or 32 distributed keys, using batches of four and prefetch 16. These were unordered, without a receipt store. Connection attempts include provisioning and simulator administration traffic.

| Transport | Replicas | Median effects/s | Median p99 | Socket opens |
|---|---:|---:|---:|---:|
| RabbitMQ | 1 | 79.6 | 59 ms | 3 |
| RabbitMQ | 2 | 79.7 | 66 ms | 4 |
| RabbitMQ | 4 | 79.7 | 58 ms | 6 |
| Service Bus simulator | 1 | 79.7 | 69 ms | 6 |
| Service Bus simulator | 2 | 79.7 | 69 ms | 8 |
| Service Bus simulator | 4 | 79.7 | 70 ms | 12 |

At this offered rate adding replicas increased connections with little change to throughput. Test higher arrival rates with production-sized handler work before adding workers.

## Queueing, overload and recovery

The one-minute RabbitMQ trials used a pool of four, four consumer workers, one event subscriber, 1 KiB data and 100 warm-up inputs. The producer scheduled arrivals independently of completion. With the default one-second driver queue the following trials measured the highest passing point of this sweep.

| Offered inputs/s | Distinct effects | Driver queue full | Effect p99 |
|---:|---:|---:|---:|
| 50 | 3,000 / 3,000 | 0 | 946 ms |
| 100 | 6,000 / 6,000 | 0 | 461 ms |
| 150 | 9,000 / 9,000 | 0 | 740 ms |
| 300 | 17,051 / 18,000 | 949 | 2,436 ms |

The rate of 150/s is a local test input. One earlier 150/s pilot reached only 8,886 of 9,000. At 300/s the measured p99 of driver queueing alone reached 2,367 ms. The rejected inputs never entered Route66. Neither the peak rate nor a single passing minute establishes production capacity.

For each eight-minute trial, offer 75/s for one minute, 150/s for one minute and 300/s for one minute. Then keep sending 75/s for five minutes. Each trial used 54,000 inputs after warm-up, eight publishers, eight admission slots, four pooled channels, four workers and prefetch eight. A bounded driver queue of 32,768 waiting call indexes lets later arrivals continue through an interruption. Every input's latency includes this queueing.

| Fault at start of double rate | Distinct effects | Effect p99 | Time from burst end to last burst settlement or effect |
|---|---:|---:|---:|
| None | 54,000 | 1.98 s | 2.924 s |
| Consumer killed, replacement launched after 5 s | 54,000 | 4.43 s | 0.003 s |
| Disposable broker suspended for 5 s then resumed | 54,000 | 5.22 s | 0.008 s |
| Handler held its PostgreSQL Inbox transaction for an extra 100 ms for inputs offered in the first 5 s | 108,000 | 36.45 s | 13.846 s |

Every confirmed input settled. The ledger saw no duplicate attempts. All four runs peaked at eight admitted calls and four rented channels. Each released all permits and retired all four created channels on shutdown. The slow case performed two outgoing effects per input. The consumer crash trial used the durable broker queue and local ledger. Store-specific lease fencing and checkpoint replay are tested separately by the Release suite. The normal latency target was exceeded under the three injected faults. All four backlogs drained within the five-minute recovery target.

## Explicit overload

These admission tests used two in-flight operations, four waiting callers, a 500 ms admission timeout, 40 tokens/s with a burst of four, and four receiver workers. A 512-index driver queue kept every arrival visible to the library. RabbitMQ had two channels. `admission` is the cold pilot. On the simulator the first two sends each took over 2.3 seconds, enough to exhaust admission even at 20/s. Budget for startup separately. In the RabbitMQ pilot the queue counter briefly read five. Releasing a queue slot before publishing its decrement allowed a concurrent increment to appear first. The fix records both under the same lock.

The `bounded` follow-up warmed one input, then deliberately offered 100/s. The library confirmed 247 of 600 on RabbitMQ and 246 of 600 on the simulator. The remaining 353 and 354 calls returned explicit overload errors. The driver correctly marks both trials incomplete. Both transports reached exactly two active operations and four waiting callers. At 20/s both confirmed all 200 inputs. Every confirmation settled and the queue and in-flight counts returned to zero. A cold and a warmed trial measure different startup conditions.

## Persistence and cleanup

Each `persistence` case delivered 100 inputs at 50/s and reconciled both outgoing effects per input. The Direct control with no receipt had p99 of 16 ms. Rows show a single run per store and use the later of the two effects. These small trials check the paths and provide starting measurements. Run multiple comparisons with a realistic business transaction before sizing a database.

| Path | Inbox p99 | Outbox p99 | Saga p99 |
|---|---:|---:|---:|
| Direct and PostgreSQL | 36 ms | 47 ms | 73 ms |
| Direct and SQL Server | 19 ms | 34 ms | 28 ms |
| Direct and MongoDB | 18 ms | 36 ms | 29 ms |
| Direct and Azure Tables on Azurite | – | – | 40 ms |
| RabbitMQ and PostgreSQL | 158 ms | 196 ms | 219 ms |

The `guarded` trials pre-aged 500 receipts, set one-second retention, then offered 500 new inputs at 50/s. Workers ran once per second, removing at most 25 receipts per page. The control allowed one page and the tuned worker allowed four. These are deliberately short test retention windows. All 12 cases produced 1,000 distinct effects each. After shutdown, the driver verified a foreign owner's receipt and, for Outbox, a pending parent and its scheduled child.

| Store | Worker | Initial expired | Final with one page | Final with four pages | Removed with four pages |
|---|---|---:|---:|---:|---:|
| PostgreSQL | Inbox | 500 | 701 | 13 | 937 |
| PostgreSQL | Outbox | 500 | 702 | 41 | 910 |
| SQL Server | Inbox | 500 | 701 | 13 | 937 |
| SQL Server | Outbox | 500 | 700 | 41 | 910 |
| MongoDB | Inbox | 500 | 701 | 2 | 949 |
| MongoDB | Outbox | 500 | 701 | 46 | 905 |

The four-page workers reduced backlog over successive windows, then followed the stream of newly expiring receipts. Final samples include arrivals between the last sweep and shutdown. For example, the PostgreSQL Outbox samples were 500, 400, 347, 298, 247, 199, 149, 99, 49, 44, 39 and 41. The earlier `cleanup` group was an eight-second PostgreSQL pilot before the driver gained the extra receipt guards. See the [time series](cleanup.csv) for the guarded trials.

## Two-hour RabbitMQ soak

The soak ran from approximately 20:14 to 22:14 UTC on the shared host, at ten events/s, with one subscriber, four workers, prefetch four, a pool of four, eight in-flight slots and eight waiting slots. It used the Phase 6 build available at the start of the test. Later changes included the queue counter ordering fix, circuit cooldown handling and performance driver refinements. This soak did not exercise rejected admission or an open circuit.

All **72,000** inputs were confirmed, observed once and settled. Effect p99 was 103 ms and settlement p99 was 114 ms. The producer recorded 72,000 rentals, a peak of four in use, four creations and four retirements. In-flight operations peaked at eight and returned to zero. No queue entry was recorded. Outstanding rentals and the net permit balance were zero after shutdown.

The [sample windows](soak.csv) use the host's monotonic clock relative to the first intended arrival. The initial window covers minutes 2–17 and the final window covers minutes 105–120. Samples came from the two processes once per second. Medians were computed from the raw samples using the same upper-middle rule as the final driver. The last two rows for each role overlap by two minutes to preserve the final 15-minute window.

| Process | Initial median managed heap | Final median managed heap | Change | Median resident change |
|---|---:|---:|---:|---:|
| Producer | 5,084,696 B | 5,361,000 B | +5.4% | +1.7% |
| Consumer | 1,023,680 B | 1,533,528 B | **+49.8%** | +3.9% |

**The consumer missed the proposed 10% heap limit.** The absolute increase was 509,848 bytes. Each comparison window had at least 900 positive samples and multiple collections. Neither window sampled a generation-2 collection. The measurements use the last reported managed heap less fragmentation across the consumer, SDK, library and instrumentation. They cannot identify which objects remained reachable. Compare retained objects after equivalent full collections on isolated Phase 5 and Phase 6 consumers before changing defaults or claiming steady-state memory stability.
