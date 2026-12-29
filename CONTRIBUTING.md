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

To pack and install the CLI from source, run:

```sh
dotnet pack src/BuildPane.Cli -c Release -o artifacts
dotnet tool install -g BuildPane --source ./artifacts
```

### Real GitHub jobs

[`RealGitHubJobsTests.cs`](tests/BuildPane.Tests/EndToEnd/RealGitHubJobsTests.cs) registers and removes real runners and dispatches jobs. Set `BUILDPANE_E2E_REPOSITORY` to a separate private repository in `owner/repository` format. For local runs, use an isolated GitHub CLI login or set `BUILDPANE_E2E_TOKEN` to a dedicated credential with access to that repository; do not use the owner's personal `gh` token as a secret. The test skips if the repository variable is unset.

```sh
dotnet test --project tests/BuildPane.Tests --configuration Release --filter-class BuildPane.Tests.EndToEnd.RealGitHubJobsTests
```

[`e2e.yml`](.github/workflows/e2e.yml) runs on Ubuntu and Windows, manually or weekly. Set the `E2E_REPOSITORY` variable and `E2E_TOKEN` secret in Actions; without both, the workflow skips the real jobs.

### Startup and releases

[`startup.yml`](.github/workflows/startup.yml) tests real startup on GitHub-hosted runners only. Do not run its scripts on a personal PC: they create users and change Remote Desktop settings. The checks cover Linux login and reboot, Windows RDP login, and macOS `launchd`; macOS login/reboot and Windows reboot are not tested.

To release, push a SemVer tag beginning with `v` (for example, `v0.1.0` or `v0.1.0-rc.1`) from `main`. [`release.yml`](.github/workflows/release.yml) validates the tag, builds and checks the assets, creates the GitHub Release, and publishes to NuGet last when configured. Versions with a hyphen are GitHub prereleases. Pull-request and manual rehearsals do not publish; they use `0.0.0-rehearsal.<run number>`.

### Dependencies

Every package that ships with BuildPane needs its name and license in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt); a test checks the names. Self-contained builds append the notices of the .NET runtime themselves.

[`dependencies.yml`](.github/workflows/dependencies.yml) looks for updates of packages and GitHub Actions every Monday and lists them in one issue. It opens no pull requests, so that every commit stays the owner's own.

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

Open pull requests against `dev`. `main` accepts only reviewed pull requests from `dev`.

Keep changes focused and add or update tests for changed behavior. Run the Release build with warnings as errors and the full test suite before opening a PR. CI runs both on Ubuntu, Windows and macOS. Describe what changed and how it was verified. Do not commit credentials, real runner credential files or captured job secrets; use synthetic fixtures and name log fixtures `*.log.txt`.

## Release rehearsal

The Release workflow runs a rehearsal on pull requests that change the workflow, its release scripts, packaging files, .NET project or shared build files, the SDK/feed/solution configuration, `LICENSE` or `THIRD-PARTY-NOTICES.txt`. It can also be started manually from GitHub Actions. It builds and tests the solution, packs and installs the tool on Windows, Linux and macOS, and runs the archived binaries on their native operating systems and architectures. On a pull request the macOS Arm64 archive is built on an Intel Mac, because GitHub often has no Apple silicon Mac free, so that binary first runs when the artifacts are verified. The rehearsal generates checksums, verifies the complete artifact set on all three systems and uploads rehearsal artifacts, but never creates a GitHub Release or publishes to NuGet. Rehearsals use `0.0.0-rehearsal.<run number>` as the package version. New pushes to the same pull request cancel older CI and rehearsal runs; runs on `main` and tags are never canceled by newer runs.

To release, push a SemVer tag on `main` (for example, `v1.2.3` or `v1.2.3-rc.1`). The workflow publishes a GitHub Release with generated notes and verifies its assets afterward, before optionally publishing to NuGet. Set the repository variable `NUGET_USER` to the NuGet.org profile name and configure a NuGet.org trusted publishing policy for repository `swigerb/BuildPane` and workflow `release.yml`. An unset variable skips NuGet with a warning; it does not block the GitHub Release. When configured, the workflow verifies that the exact published package is available from NuGet.org.
