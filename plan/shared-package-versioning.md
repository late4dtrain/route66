# One version for all Route66 packages

## Objective

Ship the entire Route66 package family at one semantic version on every release, even when a change touches only one provider. Start with a prerelease such as `v1.0.0-beta.1`. Treat this as an example until a release is explicitly authorised. Preserve separate installs, dependency boundaries and target frameworks.

## Acceptance criteria

- A single tag `vMAJOR.MINOR.PATCH` with an optional SemVer prerelease suffix selects every packable Route66 project. Reject component tags, malformed versions and build metadata, which can produce duplicate NuGet identities.
- Plan the complete set from the project files, currently 35 packages. Order dependencies before consumers. No prior Route66 packages, Git tags or live feeds are needed for the first release plan or package verification.
- Package versions and the declared minimum versions of all Route66 project dependencies match the tag exactly. A missing, duplicate, unexpected or mismatched package, dependency or symbol package blocks publishing.
- Component metadata, linked source validation, project graph checks and consumer isolation remain in place. A change to one package still releases all packages.
- Only a reviewed change merged to main after successful PR tests may be tagged. Keep the existing main ancestry check and release integration tests including live Azure. Require the protected `nuget` environment for publishing. Never give a PR publishing credentials.
- Use one NuGet Trusted Publishing policy for `Late4dTrain.Route66.*`. Allow only pushes of new packages and versions. Keep account configuration and screenshots in the ignored setup guide. Stop on publishing conflicts and document recovery from a partial push.

## Technical decisions

Use the SDK's global `-p:Version` property for all projects and project references. Keep `Route66Component` for architecture checks. Remove the component version map, lookup of historical component tags and online checks of dependencies built in the same run. Generate the release inventory once from the validated graph. Verify packages before acquiring a short-lived publishing key. Run the same versioning path in the local consumer smoke tests and PR workflow. Keep normal NuGet minimum-version semantics for consumers.

Bind the policy to `late4dtrain/route66`, workflow file `release.yml` and environment `nuget`. Restrict that environment to tags matching `v*` and store `NUGET_USER` there. The [release guide](../README.md#one-time-setup) describes the deployment rule, tag permissions and publishing scope.

## Implementation checklist

The local implementation covers the release planner, SDK version, package verification, consumer fixtures and the GitHub release workflow. The PR evidence check uses read-only GitHub access and requires the exact merge commit and a linked Component tests run on the PR's final head. The publishing job downloads the verified artifact by ID without checking out source.

- [x] Replace the release planner, verifier and their unit fixtures. Preserve graph and linked input coverage.
- [x] Simplify MSBuild and pack the smoke consumers' feed with a single synthetic prerelease.
- [x] Update the release workflow, including gating, artifact handling and dependency-ordered publication.
- [x] Update release guidance, first-release prerequisites and the private setup record.
- [x] Verify the policy's workflow, environment, push permissions and single `Late4dTrain.Route66.*` pattern. Confirm that the publishing job uses only the verified inventory.
- [x] Rehearse all 35 packages, including prerelease and stable examples, without pushing a tag. Reject extra files in the release folder and package archives.
- [ ] After PR approval and merge, recheck live permissions, the policy and the exact release commit before any authorised tag.

## Dependencies and verification

The local checks require the .NET 10 SDK, Python and restored dependencies. Use fresh package directories for each version.

1. Restore the solution. Run `python -B .github/scripts/release.py check` and `python -B -m unittest discover -s .github/scripts -p "test_*.py"`. Include rejected tags, dependency ordering, wrong or incomplete packages and mixed versions.
2. Run `python -B .github/scripts/smoke_packages.py` and inspect the minimal, provider and combined consumers. Run Release component tests excluding integration suites and lint the workflow.
3. Plan `v1.0.0-pre` and `v1.0.0-beta.1` locally without creating a tag. For each tag, pack the planned projects into a fresh directory with the shared version and run `verify`. Inspect all 35 packages and their symbols. Repeat for a stable example. Do not sign in or publish.
4. Later, on separate approval, review the PR and ensure checks pass, merge, verify the exact main commit and confirm live Azure prerequisites, NuGet policy status and environment restrictions before tagging. Confirm the complete version is available on NuGet after publishing.

## Risks and recovery

The wildcard covers all 35 current packages and future IDs under the same prefix. Review package additions and renames in the PR because matching IDs fall within the publishing scope automatically. A private repository's policy may expire before the first release. Check its status before tagging.

NuGet publication is per package and cannot be atomic. If a push fails, stop, inspect the published subset against the original verified artifacts and reconcile before continuing. Never move a release tag or overwrite packages. All packages share the version bump required by the most significant change.
