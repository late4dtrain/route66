# Verifying package dependencies

Run from the repository root with Python 3.11 or later and the .NET 10 SDK. Restore the solution first. The source graph and the graphs of locally packed consumers can select different package assets.

## Offline package checks

```sh
dotnet restore src/Route66.slnx
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

After restore, the smoke test uses the global package cache as a local feed for external dependencies. It builds all Route66 packages at the same temporary prerelease version, checks their NuGet metadata and restores consumers into a new packages directory. It verifies that every direct and transitive Route66 package resolves to that version and checks for unrequested sibling providers, broker clients and drivers. The Direct executable runs without a broker. The Tables consumers compile their registration code without connecting to a storage account.

## Online release-readiness check

```sh
python -B .github/scripts/smoke_packages.py --audit-report artifacts/dependency-audit.json
```

The [component workflow](../.github/workflows/component-tests.yml) runs this command in both fast-check paths. The standard job uploads the `dependency-audit` JSON artifact when available on pushes to `main` and manual runs. On PRs this job requires a non-empty head repository ID matching the base repository and human accounts for both the PR author and the event sender.

For [all other PRs](local-certification.md#fork-and-bot-isolation), the isolated job enforces the audit exit code and discards the report with the container. It uploads no artifact. To obtain a report after review, run the command above on the reviewed revision in a trusted checkout.

Offline runs leave any existing report untouched. Each online attempt starts with an incomplete result to prevent a stale success from masking a build failure. A complete run records UTC time, SDK, source, project names, targets, resolved package counts, runtime information and findings with the dependency path, severity and advisory. Keep any retained report with the tested commit. The output excludes credentials, local paths and raw responses.

The [audit](../.github/scripts/dependency_audit.py) uses a fresh HTTP cache and the [NuGet advisory feed](https://api.nuget.org/v3/index.json). It checks every project in both solutions against restored assets and reads direct and transitive vulnerability results from the CLI. A clean project can lack a frameworks collection in the vulnerability report. Its installed targets are still recorded from the assets file.

| Status | Exit | Action |
|---|---|---|
| `passed` | Zero | Review any remaining low or moderate findings before release. |
| `blocked` | Nonzero | Resolve high and critical advisories and repeat the audit on fresh packages. |
| `incomplete` | Nonzero | Check the restore, SDK, report format and feed access. A previous report cannot certify the new build. |

For independent diagnosis, run the following against the restored solution. The CLI can return zero even when a package is affected.

```sh
dotnet nuget why src/Route66.slnx System.Text.Json
dotnet list src/Route66.slnx package --vulnerable --include-transitive --no-restore --format json
```

## Azure Tables provider

The Tables provider sets a direct `System.Text.Json` minimum of 10.0.16. This covers [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and [CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89). Other Route66 components retain their own dependency floors.

- `Tables.Standard` restores just the packed provider for .NET Standard 2.1 and checks the actual JSON package version. The provider's NuGet metadata must declare the patched minimum.
- `Sagas.AzureTableStorage` uses the same package on .NET 10. The executable records the loaded JSON assembly identity, product version and runtime version. The assembly identity can remain 10.0.0.0 across servicing updates. Check the product version and patch the deployed runtime independently.
- `Tables.Combined` compiles the provider with saga registration, JSON serialization and in-memory Outbox. A dependency downgrade, incompatible version range or unrelated provider fails the smoke build.
