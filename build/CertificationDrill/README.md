# Local recovery and upgrade drill

Use the [local certification runner](../../.github/scripts/certify_local.py) from the repository root with the simulator profile supplied privately. The runner creates a private package feed, checks the packages and starts disposable RabbitMQ and PostgreSQL services. Run the command below only after accepting the SQL Server container terms.

```sh
python -B .github/scripts/certify_local.py --accept-sql-server-eula
```

The [controller](../../.github/scripts/certification_drills.py) builds two .NET 10 Release applications from this directory. It verifies the restored Route66 package hashes against the feed. Each publication, dispatch, subscriber and observation runs in a separate process. The controller accepts only the runner's generated loopback settings. The PostgreSQL role must be able to create isolated databases. The runner owns the disposable containers and removes them at the end.

## Expected behaviour

- The producer stages an order and its outgoing event in one PostgreSQL transaction. Each inspection looks up every producer operation by its original key and fingerprint and verifies that it still identifies the staged message. Two named subscribers, `board` and `mail`, each commit a business effect and an inbox receipt in their own transaction. An independent RabbitMQ queue records publication identities.
- [Injected exits](Faults.cs) use code 81 immediately before inbox commit, 82 after commit before acknowledgement and 83 after confirmed publication before outbox checkpoint. The controller checks the precise exit code, durable rows and queue depths before launching replacements. Every other exit fails the drill.
- The new handler accepts the retiring wire name. A reader that cannot deserialize an already committed body must acknowledge the duplicate. For the writer cutover both new listeners start first, then a saved v1 event is converted and published as v2. One deliberately stale listener must reject its separate copy. A new v2 operation follows. Both projections must record the `converted` channel for the upgraded event and `native` for the new v2 event. A directly consumed v1 event has no channel.
- Rollback uses a pending v1 operation on the same schema. With all workers stopped, PostgreSQL clones the database to a snapshot and restores the snapshot into an isolated database. The controller reconciles every previous receipt, effect and pending position before enabling consumers. Both the restored copy and the original drain independently via v1 workers. This tests a local, quiescent database snapshot. Remote backups, point-in-time restoration and old schema migration are outside its scope.

## Evidence

Under the run's `recovery/` directory, `ledger.jsonl` records offered inputs before staging, original message identity hashes, stream positions, expected subscribers, settlements, duplicate receipts and verified effects. `result.json` contains the reconciled cases, ledger and worker hashes. Elapsed times for crash cases run from detection of the injected exit through reconciliation, including process startup. Other cases start after staging and verifying the pending operation, and finish after reconciliation. The upgrade includes stale queue and reader setup. Backup and rollback include the snapshot, restore and both drains. Restored effects are separate from the live totals.

A pass requires seven live inputs, fourteen protected effects and no unexplained rows, deliveries, leases or settlements. Before reporting success the controller checks the saved ledger against all seven cases in order, each with offered, staged and reconciled entries. A partial ledger or a missing result leaves the run incomplete. The [negative tests](../../.github/scripts/tests/test_certification_drills.py) run without Docker.

```sh
python -B -m unittest discover -s .github/scripts -p test_certification_drills.py
```
