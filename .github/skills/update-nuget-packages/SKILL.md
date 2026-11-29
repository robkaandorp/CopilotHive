---
name: update-nuget-packages
description: Reusable procedure for updating centrally managed NuGet packages to stable releases and verifying compatibility.
---

# Update NuGet Packages Skill

## Prerequisites

From the repository root, check for a suitable installed SDK with `dotnet --list-sdks`. If `dotnet` is missing, load and follow the `install-dotnet-sdk` skill first.

## Update Centrally Managed Packages

From the repository root, use the built-in .NET 10+ command:

```bash
dotnet package update --project CopilotHive.slnx
```

The command writes central versions to `Directory.Packages.props` and performs implicit restores. Record its package/version output. If it selects a prerelease, correct that package using its latest stable version on nuget.org:

```bash
dotnet package update <PackageId>@<latest-stable-version> --project CopilotHive.slnx
```

Never accept a version with a prerelease suffix. Keep Central Package Management enabled (`ManagePackageVersionsCentrally=true`) and all `PackageReference` entries version-less; do not hand-edit version numbers to perform the update.

Keep `SharpCoder` and `SharpCoder.Providers` on the same version. Keep the three `Grpc.*` packages aligned where their published release line permits, and keep EF Core Design, EF Core Sqlite, and Microsoft.Data.Sqlite on compatible runtime bands. Do not force unrelated package families to share a version.

`TreatWarningsAsErrors` means implicit restore warnings can fail the update. Diagnose and fix the cause, or use a narrowly scoped, environment-conditioned override for the update invocation only. Never permanently suppress warnings or weaken `Directory.Build.props`.

## Verify and Validate

Check for remaining outdated packages:

```bash
dotnet package list --outdated --project CopilotHive.slnx
```

If unavailable, use `dotnet list CopilotHive.slnx package --outdated`. Confirm no direct package remains outdated against a stable version without a documented incompatibility.

Use the project's build skill for a Release build and its test skill for the full test suite; do not substitute hardcoded framework-specific build or test commands.

Fix only concrete incompatibilities caused by package updates, with minimal changes. Document any justified exception with the exact error and highest working stable version. Never delete or weaken tests to hide a behavior change.
