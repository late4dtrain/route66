# Azure SQL readiness and access checks

Only the trusted, admitted live workflow may run these checks. Build from the pinned control checkout with `dotnet build build/live-sql-probe/LiveSqlProbe.csproj -c Release` before obtaining any credentials. For each check, start a fresh process using `dotnet build/live-sql-probe/bin/Release/net10.0/LiveSqlProbe.dll <mode>`. The setup VM runs all three modes. The isolated test VM repeats the schema probe using its own observed address before running any candidate code. Candidate builds run in separate, unprivileged containers. A nonzero result blocks the suite and requires cleanup.

The [trusted launcher](../live_identity.py) must verify the deployment, tenant, identity, client, audience, recipient and expiry before issuing the process environment. The probe accepts only `route66-sql-<release-label-or-manual>-<20 lowercase hex digits>.database.windows.net`, database `route66_tests`, mandatory encryption and certificate validation. It checks the actual server, Azure SQL engine edition 5, database and the address SQL reports for the client before each operation. A missing or mismatched address fails the check. Bounded retries allow time for firewall and identity propagation.

## Process inputs

Pass one set of `ROUTE66_LIVE_SQL_` variables per process. The fields are `SERVER` (fully qualified host), `DATABASE`, `PRINCIPAL` (managed identity object ID), `CLIENT_ID`, `TENANT_ID`, `TOKEN` (SQL audience only) `EXPIRES` (UTC Unix seconds) and `EXPECTED_IPV4` (the invoking runner’s observed public IPv4 address). Pass the token only in memory. Exclude inherited credentials, especially `ROUTE66_SQLSERVER_CONNECTION_STRING`. The setup process additionally needs `ROUTE66_LIVE_SQL_RUNTIME_CLIENT_ID` and `ROUTE66_LIVE_SQL_SCHEMA_CLIENT_ID` from the [audited identity inventory](../../deploy/azure/bootstrap/README.md). Never log inputs or raw SQL diagnostics.

| Mode | Assigned identity | Purpose |
|---|---|---|
| `setup` | Reusable SQL setup identity | Verify `dbo`, create two contained application users with distinct [client-ID SIDs](https://learn.microsoft.com/en-us/sql/t-sql/statements/create-user-transact-sql?view=azuresqldb-current) and grant limited rights in one transaction. Reject conflicting existing users. |
| `runtime` | Runtime managed identity | Verify the contained user and SID, insert, update, read and delete one row on the probe table. Roll back the transaction and verify that an actual table creation attempt fails with permission denied. |
| `schema` | Dedicated schema-test managed identity | Verify the contained user, SID and required rights. Create, populate and drop a disposable table inside a rolled-back transaction. |

Only the schema-test identity goes to the isolated Azure SQL inventory. Its tests use dynamic tables and indexes in `dbo`, create fresh saga schemas and inspect [execution plans](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-statistics-xml-transact-sql?view=azuresqldb-current) for recovery queries. Those scenarios require `CREATE TABLE`, `CREATE SCHEMA`, `SHOWPLAN`, and DML and `ALTER` on `dbo` in the dedicated empty database. Keep this identity out of shared databases. Neither contained user is eligible for role membership, administrator permissions or grants with delegation.

The [SQL test factory](../../src/Testing/SqlTestDatabase.cs) uses one [SqlClient access-token callback](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/azure-active-directory-authentication#use-accesstokencallback) per profile. It rechecks expiry and the identity before connection checkout, including pooled connections. If the grant cannot cover the run, stop and retry the full workflow after cleanup and the reuse deadline. The candidate cannot mint tokens.

Use the [deployment cleanup and recovery procedure](../../deploy/azure/terraform/README.md) after every attempt. Verify the disposable database, server and both firewall rules are gone. Preserve the six reusable identities, their federations, the verified role baseline and the token expiry evidence. The contained users and their grants belong only to that database.
