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
| `src/BuildPane.Runner` | Project for runner downloads, registration, supervision and diagnostics |
| `src/BuildPane.Platform` | Project for host metrics, daemon IPC and OS startup |
| `src/BuildPane.Cli` | Project for CLI commands and the terminal dashboard |
| `tests/BuildPane.Tests` | Automated tests and synthetic runner fixtures |
| `tests/BuildPane.FakeListener` | Stand-in for the runner listener used by integration tests |
| `docs/architecture.md` | Component boundaries and behavior |

## Pull requests

Keep changes focused and add or update tests for changed behavior. Run the Release build with warnings as errors and the full test suite before opening a PR. CI runs both on Ubuntu, Windows and macOS. Describe what changed and how it was verified. Do not commit credentials, real runner credential files or captured job secrets; use synthetic fixtures and name log fixtures `*.log.txt`.
