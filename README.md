# BuildPane

**All the build panes. None of the build pain.**

*Take the pain out of local GitHub builds—one pane at a time.*

![BuildPane dashboard with a running job and live output](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-running.svg)

BuildPane manages GitHub's official `actions/runner` on Windows, macOS and Linux. It gives local runners a live terminal dashboard with job steps, host metrics and redacted output.

## Quickstart

Download the self-contained binary for your operating system and architecture from [GitHub Releases](https://github.com/swigerb/BuildPane/releases). No .NET installation is needed. Extract it and put `buildpane` (`buildpane.exe` on Windows) on your `PATH`. To verify the download, compare its SHA-256 checksum with `SHA256SUMS` from the same release.

The binaries aren't code-signed yet. After verifying the checksum, on macOS you can clear the browser's quarantine flag with `xattr -d com.apple.quarantine buildpane`; on Windows, SmartScreen may warn—choose **More info**, then **Run anyway**.

```sh
buildpane init
buildpane watch
```

The .NET global tool is not on NuGet.org yet. Once published, it will be installable with `dotnet tool install -g BuildPane` and requires the .NET 11 runtime. To build from source now, install the .NET SDK pinned in [global.json](https://github.com/swigerb/BuildPane/blob/main/global.json), then run:

```sh
dotnet pack src/BuildPane.Cli -c Release -o artifacts
dotnet tool install -g BuildPane --source ./artifacts
buildpane init
buildpane watch
```

Self-contained downloads and the starter Winget and Homebrew packaging are described in the [packaging guide](https://github.com/swigerb/BuildPane/blob/main/docs/packaging.md). Winget and Homebrew installs are not available until the owner submits the manifests and publishes a tap.

Run `buildpane --help` to see the available commands. The GitHub CLI (`gh`) is optional; setup also supports manual registration tokens. `buildpane init --help` lists options such as `--repo`, `--ephemeral` and `--token-stdin`.

## Commands

| Command | What it does | `--json` |
| --- | --- | --- |
| `buildpane` / `buildpane watch` | Open the dashboard; attach to a daemon if one is running | Yes (`watch`; the default command also accepts it) |
| `buildpane init` | Set up a runner interactively | No |
| `buildpane runner add`, `buildpane runner remove <runner>`, `buildpane runner update <runner>` | Register, remove or update a runner by configured ID | No |
| `buildpane runner pause <runner>`, `buildpane runner resume <runner>` | Drain and pause one runner, or resume it | No |
| `buildpane watch` (`H` history) | Select recent runs with arrows and Enter; Esc returns, X confirms rerunning failed jobs | No |
| `buildpane runner list` | List configured runners | Yes |
| `buildpane start` | Start the daemon; `--watch` opens the dashboard | Yes |
| `buildpane stop` | Drain jobs and stop the daemon; `--force` cancels jobs | No |
| `buildpane daemon` | Supervise runners in the background | Yes (streams log entries) |
| `buildpane status` | Show runners, daemon status, active jobs and disk health | Yes |
| `buildpane clean` | Reclaim stale runner work folders and diagnostic logs | Yes |
| `buildpane history`, `buildpane stats` | Show the latest 50 runs or statistics for all matching history; use `--limit` to change how many | Yes |
| `buildpane logs <run-id>`, `buildpane logs --last-failed` | Show failed steps and redacted log excerpts; a run ID shows all matching jobs | Yes |
| `buildpane rerun <run-id>` | Rerun failed jobs through `gh` | No |
| `buildpane startup enable`, `buildpane startup disable` | Configure startup with the operating system | No |
| `buildpane startup status` | Inspect startup registration and health | Yes |
| `buildpane doctor` | Check the runner, hooks, GitHub access, disk and startup | Yes |

Use `buildpane watch --no-tui` for plain-text output when you don't want the dashboard. Redirected output also uses plain text automatically. `--json` writes clean JSON to stdout; diagnostics go to stderr.
Use `buildpane watch --notify` for terminal notifications when jobs finish. Configure `notifications.onFailure` or `notifications.onComplete` to enable them by default; both are off initially. Notifications are never emitted in plain text, JSON or redirected output.
`buildpane init` and `buildpane runner add` print a ready-to-copy `runs-on` snippet with the default and custom labels, plus the runner group when configured.

In the dashboard, `P` pauses log scrolling; use `↑`/`↓` to scroll one line, `PgUp`/`PgDn` to scroll one page, and `End` to resume at the live tail. The paused indicator shows lines back / matching lines. `N` cycles all runners and individual runners; `F` filters to warnings and errors.

The dashboard shows `[runner update]` when a newer GitHub Actions runner release is known for an installed runner. The background check is cached for a day and never blocks startup.
The active job shows known steps, elapsed time and a historical average when available. Run numbers link to GitHub in supported terminals; the fleet shows each runner's current job or idle state.

If `buildpane runner remove <runner>` cannot delete the installation folder, close anything using it and retry the same command. BuildPane skips GitHub unregistration when it already completed. Use `--local-only` to remove local configuration without unregistering from GitHub.

`buildpane clean --dry-run` previews deletion. The default `--older-than 7` removes work only when its newest entry and the top-level folder are at least seven days old; `--older-than 0` allows any age. Use `--runner <id>` to select one runner or `--diag-only` to leave work folders untouched. The tool cache (`_tool`), runner bookkeeping (`_actions`, `_temp`, `_PipelineMapping`) and loose work-folder files are preserved. Current runner and worker logs are preserved; links are removed but never followed. A daemon-supervised runner can be cleaned once it is fully paused and its runner lock is free; draining, busy and idle supervised runners are skipped. Cleanup also skips a paused runner when another operation, such as update or removal, holds its lock. Resume is accepted during cleanup, but the listener waits until cleanup finishes. For a local watch or another supervised runner, stop BuildPane supervision with `buildpane stop` and retry. An external runner listener or worker also causes its runner to be skipped; stop that runner and retry. Activity is checked again before deletion, but an external runner started in the small window after that check cannot be prevented; stop external runners before cleaning. A checkout containing both `config.sh` and `run.sh` (for example, actions/runner itself) is treated as a runner installation and preserved with exit code `1`. Locked files are reported, and other entries are still cleaned. Exit code `1` means a cleanup or access failure; skipped busy, missing or newer entries alone return `0`. `--json` still emits a result for partial failures. `status` and `doctor` report total `_work` size (including the tool cache); `status --json` calls it `workBytes`. An unmeasured size is shown as unavailable.

## Start with your operating system

On Windows, `buildpane startup enable --mode interactive` opens a terminal at login; `buildpane startup enable --mode background` runs headlessly. macOS (`launchd`) and Linux (`systemd --user`) support only `buildpane startup enable --mode background`. Use `buildpane startup status` to check registration and `buildpane startup disable` to remove it.

On macOS and Linux, the background service restarts after an unsuccessful exit, not after a clean `buildpane stop`. If a daemon is already running, enabling startup keeps the service active alongside it; if that daemon disconnects unexpectedly or ends with an error, the service restarts supervision. Invalid configuration is logged and does not restart repeatedly; fix `config.json` and start the service again.

On Linux, if a local `watch` holds supervision when the service starts, it retries every 10 seconds until it can take over after the watch closes.

On macOS and Linux, Unix daemon sockets have short path limits. If `start`, `daemon` or `doctor` reports that the path is too long, set `BUILDPANE_HOME` to a shorter path. On Linux, when `BUILDPANE_HOME` is unset, you can also set `XDG_RUNTIME_DIR` to a short absolute directory.

In background mode, use `buildpane watch` to attach; closing that terminal does not stop builds. On Linux, if you need startup without a login session, use `loginctl enable-linger`.

## Architecture

BuildPane supervises GitHub's unmodified runner and combines listener output, worker diagnostics and job hooks into the dashboard. The runner and platform services are separate; a local daemon can own supervision while dashboards attach and detach. Run history and duration estimates are stored locally in SQLite. See [Architecture](https://github.com/swigerb/BuildPane/blob/main/docs/architecture.md) for details.

## Security

Use self-hosted runners only with private repositories you trust. Workflows execute with your account's permissions; public repositories can let pull-request contributors run code on your machine. See [Security](https://github.com/swigerb/BuildPane/blob/main/SECURITY.md) for warnings, credentials and redaction limits.

Existing job hooks still run and their nonzero exit codes block jobs by default. BuildPane's own telemetry failures never block jobs. To ignore failures from chained hooks, set `"hooks": { "ignoreChainedHookExitCode": true }` in `config.json` (default: `false`). Changes apply when supervision starts or you run `buildpane runner update <runner>`.

## Real GitHub job tests

The opt-in end-to-end test registers temporary runners on a **private test repository** and runs passing, failing and cancelled jobs. It checks history, statistics, secret redaction and the interactive dashboard. It requires GitHub CLI authentication and the `Scenario` workflow in that repository. Run it with:

```sh
dotnet build BuildPane.slnx -c Release
BUILDPANE_E2E_REPOSITORY=owner/private-test-repo dotnet test --project tests/BuildPane.Tests -c Release --no-build --filter-class BuildPane.Tests.EndToEnd.RealGitHubJobsTests
```

On PowerShell, set `$env:BUILDPANE_E2E_REPOSITORY = "owner/private-test-repo"` before running the test. The scheduled/manual CI workflow uses `E2E_REPOSITORY` and the `E2E_TOKEN` secret; it skips with a warning when they are absent. The token needs repository **Actions: write** (dispatch and cancel runs and read jobs), **Administration: write** (manage self-hosted runners), and **Contents: read** (checkout); GitHub's metadata read permission is implicit. The test removes its runners and cancels only its own runs on failure.

## History and stats

Press `H` in the dashboard to open recent runs and repository statistics.
The header shows wall-clock runtime and estimated minutes saved. `buildpane stats` separates runtime, rounded billable minutes and Linux-equivalent minutes saved overall and per repository; `--json` preserves those fields and includes the configured multipliers (`minuteMultipliers` is `null` when configuration cannot be read). Statistics remain available when configuration is invalid. The defaults are Linux 1x, Windows 2x and macOS 10x, configurable under `settings.minuteMultipliers`. These are estimates; GitHub's published prices give slightly different ratios, and public or skipped jobs count as zero.

![BuildPane history and statistics view](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-history.svg)
