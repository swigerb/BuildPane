# Contributing

## Prerequisites

- Git
- The .NET SDK selected by [`global.json`](global.json) (currently `11.0.101`; prerelease SDKs are disabled)
- Access to the NuGet feed configured in [`nuget.config`](nuget.config) to restore dependencies

## Build and test

Run from the repository root:

```sh
dotnet build BuildPane.slnx --configuration Release --warnaserror
dotnet test --solution BuildPane.slnx --configuration Release --no-build
```

The solution uses .NET 11. Tests run with xUnit v3 on Microsoft.Testing.Platform. To run one test area:

```sh
dotnet test --project tests/BuildPane.Tests --filter-class "BuildPane.Tests.Core.*"
```

## Repository layout

| Path | Contains |
| --- | --- |
| `src/BuildPane.Core` | Domain contracts, configuration, redaction and SQLite history |
| `src/BuildPane.Runner` | Runner downloads, registration, supervision and diagnostics |
| `src/BuildPane.Platform` | Host metrics, daemon IPC and OS startup |
| `src/BuildPane.Cli` | CLI commands and the terminal dashboard |
| `tests/BuildPane.Tests` | Automated tests and synthetic runner fixtures |
| `tests/BuildPane.FakeListener` | Stand-in for the runner listener used by integration tests |
| `docs/architecture.md` | Component boundaries and behavior |

## Pull requests

Keep changes focused and add or update tests for changed behavior. Run the Release build with warnings as errors and the full test suite before opening a PR. CI runs both on Ubuntu, Windows and macOS. Describe what changed and how it was verified. Do not commit credentials, real runner credential files or captured job secrets; use synthetic fixtures and name log fixtures `*.log.txt`.

## Release rehearsal

The Release workflow runs a rehearsal on pull requests (except changes limited to `docs/**`, `.squad/**`, `tests/**` or root Markdown other than `README.md`) and can also be started manually from GitHub Actions. It builds and tests the solution, packs and installs the tool on Windows, Linux and macOS, and runs all six archived binaries on their native operating systems and architectures. It generates checksums, verifies the complete artifact set on all three systems and uploads rehearsal artifacts, but never creates a GitHub Release or publishes to NuGet. Rehearsals use `0.0.0-rehearsal.<run number>` as the package version.

To release, push a SemVer tag on `main` (for example, `v1.2.3` or `v1.2.3-rc.1`). The workflow publishes a GitHub Release with generated notes and verifies its assets afterward, before optionally publishing to NuGet. Set the repository variable `NUGET_USER` to the NuGet.org profile name and configure a NuGet.org trusted publishing policy for repository `swigerb/BuildPane` and workflow `release.yml`. An unset variable skips NuGet with a warning; it does not block the GitHub Release. When configured, the workflow verifies that the exact published package is available from NuGet.org.
