# BuildPane PRD (user's request, authoritative)

# Mission: Build `BuildPane` — Cross-Platform Spectre.Console Local GitHub Actions Runner Manager & Live Dashboard

You are building **BuildPane**, an open-source (MIT-licensed), cross-platform C# / .NET console application and developer tool hosted at `https://github.com/swigerb/BuildPane` (CLI command: `buildpane`, .NET Global Tool package ID: `BuildPane`).

**Brand Tagline:** *"All the build panes. None of the build pain."* (Subtitle: *"Take the pain out of local GitHub builds—one pane at a time."*)

> **Important Boundary:** Squad is used strictly as our development team to architect, implement, test, and document BuildPane. Do NOT include any Squad runtime dependencies, branding, or references inside the shipping BuildPane application.

## 1. Problem & Product Vision

Developers working on private repositories routinely exhaust monthly GitHub Actions minutes. GitHub's official `actions/runner` is free for self-hosted execution, open source (MIT), and supports Windows, Linux, and macOS (x64 and ARM64), but its out-of-the-box UX is bare plain-text stdout, tedious manual download/registration, poor visibility into active steps and host resource load, and awkward OS startup management.

**BuildPane** wraps GitHub's official `actions/runner` distribution to deliver:
1. **Effortless local runner lifecycle management** (download, SHA-256 verification, registration, multi-runner fleet support, persistent or `--ephemeral` auto-recycling, upgrades, and diagnostics).
2. **A rich, responsive `Spectre.Console` `LiveDisplay` multi-pane terminal dashboard** showing live runner status, current job metadata (repo, workflow, branch, commit SHA, actor), step-by-step progress, host CPU/RAM/disk gauges, rolling colorized logs (with secret redaction), recent run history, and estimated GitHub Actions minutes saved locally.
3. **First-class OS startup support**—specifically including seamless **Start with Windows** options (both interactive terminal at login and headless background mode with live attach) plus full cross-platform parity on macOS (`launchd`) and Linux (`systemd --user`), running everywhere `Spectre.Console` runs.

## 2. Technology Stack & Constraints

- **Runtime & Language:** Latest C# and **.NET 11** (`net11.0`) with nullable reference types enabled, implicit usings, and `TreatWarningsAsErrors` enabled across the solution.
- **UI & CLI:** `Spectre.Console` (`0.57.2+`) and `Spectre.Console.Cli` for structured subcommands and `AnsiConsole.Live(...)` dashboard rendering. Use `Spectre.Console.Testing` for deterministic UI/CLI tests.
- **Persistence:** Lightweight local SQLite database (`Microsoft.Data.Sqlite`) in OS-appropriate user data paths (`%LOCALAPPDATA%/BuildPane` on Windows, `~/.local/share/buildpane` on Linux, `~/Library/Application Support/BuildPane` on macOS) for run history, duration analytics, and minutes-saved tracking, plus a clean human-editable `config.json` in the OS config directory.
- **Cross-Platform Parity:** Must compile cleanly and run on Windows (x64/ARM64), Linux (x64/ARM64), and macOS (ARM64/x64) without platform-specific crashes. Guard OS-specific interop (e.g., Windows Task Scheduler / Startup / Service helpers) cleanly behind platform abstractions (`OperatingSystem.IsWindows()`, `IsLinux()`, `IsMacOS()`).
- **Zero External Runtime Requirements:** Do not require Python, Node.js, or Docker to run BuildPane itself. Optionally detect and leverage the GitHub CLI (`gh`) if installed to streamline runner registration tokens, with a full manual registration-token fallback.

## 3. Solution Architecture

Create a clean, modular solution (`BuildPane.slnx` or `BuildPane.sln`) under `src/` and `tests/`:

1. **`src/BuildPane.Core`**
   - Domain models (`RunnerProfile`, `RunnerState`, `JobExecution`, `JobStep`, `LogEntry`, `HostMetricsSnapshot`, `DashboardSnapshot`, `RunHistorySummary`).
   - Configuration loader/saver with JSON schema validation (`System.Text.Json` source-generated contexts for fast startup and AOT-friendliness).
   - Secret redaction engine (`SecretRedactor`) that masks GitHub `::add-mask::` values, GitHub PATs (`ghp_`, `github_pat_`, `gho_`, `ghs_`), Bearer tokens, and common key/token patterns before rendering or writing logs.
   - SQLite history repository (`IRunHistoryStore`) tracking repo, workflow, job name, branch, commit SHA, result, start/end timestamps, duration, and estimated GitHub Actions minutes saved.

2. **`src/BuildPane.Runner`**
   - **Distribution Manager (`RunnerDownloader`):** Queries GitHub Releases API (`actions/runner`) for the latest release matching current OS & architecture (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`), downloads with a `Spectre.Console` progress bar, verifies the official SHA-256 hash from release notes/assets, and extracts safely.
   - **Registration Manager (`RunnerRegistrar`):** Wraps `config.cmd` / `config.sh` for repository or organization scope, custom labels, work folder, and optional `--ephemeral` mode. Supports automatic token acquisition via `gh api -X POST repos/{owner}/{repo}/actions/runners/registration-token` (when `gh` is authenticated) or interactive token entry. **Must display a clear security warning if the target repository is detected as public.**
   - **Process Supervisor (`RunnerSupervisor`):** Launches and supervises `run.cmd` / `run.sh` (or `bin/Runner.Listener`) via `System.Diagnostics.Process` with redirected stdout/stderr, graceful `Ctrl+C`/shutdown handling (draining active job before exit when requested), exponential backoff on crash, and automatic re-registration/restart loop for `--ephemeral` runners.
   - **Dual Telemetry Collector:**
     - **Official Runner Job Hooks (`HookManager`):** Generates cross-platform `.ps1` (Windows) and `.sh` (Linux/macOS) scripts wired to `ACTIONS_RUNNER_HOOK_JOB_STARTED` and `ACTIONS_RUNNER_HOOK_JOB_COMPLETED`. Hooks atomically write structured JSON event files containing `GITHUB_REPOSITORY`, `GITHUB_WORKFLOW`, `GITHUB_JOB`, `GITHUB_RUN_ID`, `GITHUB_RUN_NUMBER`, `GITHUB_REF_NAME`, `GITHUB_SHA`, `GITHUB_ACTOR`, and timestamps to BuildPane's event queue directory. **CRITICAL:** Hooks MUST be fast, non-blocking, trap all errors, always exit `0` (so telemetry never fails a CI job), and preserve/chain any pre-existing user hooks cleanly on install and restore them on uninstall.
     - **Stdout & `_diag/Worker_*.log` Tailer (`DiagnosticsParser`):** Parses runner state transitions (`Listening for Jobs`, `Running job:`, `Job ... completed with result:`) and tails the active `_diag/Worker_*.log` file to extract real-time step start/finish events, durations, and warning/error annotations without reading `.credentials` or runner secrets.

3. **`src/BuildPane.Platform`**
   - **Host Metrics Provider (`IHostMetricsProvider`):** Lightweight cross-platform sampler for CPU %, memory used/total, and free disk space on the runner `_work` drive (with configurable low-disk warning threshold).
   - **Background Host & Live Attach IPC (`IRunnerBridge`):** Enables decoupled operation where a background `buildpane daemon` process supervises all configured runners and streams state snapshots + log lines over a local Named Pipe (Windows) / Unix Domain Socket (Linux/macOS) or atomic state/event channel so `buildpane watch` can attach and detach freely without killing running builds.
   - **OS Startup Manager (`IStartupManager`):**
     - **Windows (`WindowsStartupManager`):**
       - `--mode interactive`: Registers a per-user Windows Startup entry or Task Scheduler `AtLogon` task launching Windows Terminal (`wt.exe` if present, falling back to `conhost`) executing `buildpane start --watch`.
       - `--mode background`: Registers a per-user Task Scheduler task (`AtLogon` or elevated `AtStartup`) or Windows Service running `buildpane daemon` headlessly, allowing `buildpane watch` to attach anytime.
     - **macOS (`MacOsStartupManager`):** Generates and loads/unloads `~/Library/LaunchAgents/com.swigerb.buildpane.plist`.
     - **Linux (`LinuxStartupManager`):** Generates and enables/disables `~/.config/systemd/user/buildpane.service`.

4. **`src/BuildPane.Cli`**
   - Built with `Spectre.Console.Cli` and clean command modules:
     - `buildpane` (default) / `buildpane watch`: Starts supervised runners (or attaches to a running background daemon) and opens the full `Spectre.Console` `LiveDisplay` dashboard.
     - `buildpane init`: Interactive `Spectre.Console` onboarding wizard (download `actions/runner`, pick repo/org, labels, persistent vs. ephemeral, optional startup-with-OS setup).
     - `buildpane runner add | list | remove | update`: Manage multiple local runner instances on one machine.
     - `buildpane daemon`: Headless supervisor mode (ideal for OS startup/background hosting, with `--json` structured log option).
     - `buildpane status`: Quick non-interactive snapshot table of configured runners, daemon status, active jobs, and disk health (also supports `--json`).
     - `buildpane history` & `buildpane stats`: Tabular build history and bar-chart breakdown of runs, pass/fail rates, average durations, and estimated GitHub Actions minutes saved.
     - `buildpane startup enable [--mode interactive|background] | disable | status`: Configure and verify auto-start on Windows, macOS, or Linux.
     - `buildpane doctor`: Environment diagnostics checking `actions/runner` binaries, permissions, GitHub connectivity, `gh` CLI auth, hook integrity, available disk space, and startup registration.
   - **Non-Interactive Fallback:** Automatically detects redirected output or `--no-tui` and switches cleanly to clean timestamped plain-text streaming without ANSI cursor corruption.

## 4. `Spectre.Console` `LiveDisplay` Multi-Pane Dashboard Design

Design the `LiveDisplay` (`AnsiConsole.Live(rootLayout).AutoClear(false).Overflow(VerticalOverflow.Ellipsis)`) to look sharp, scannable, and flicker-free at 4–5 FPS (200–250ms `PeriodicTimer`) driven exclusively from immutable `DashboardSnapshot` records on a single UI render thread:

- **Responsive `Layout` Grid** (adapts gracefully to terminal resize, collapsing side panes cleanly on narrow terminals under 100 columns):
  1. **Top Header Pane (3 lines):** `BuildPane` branding + version, mode indicator (`Local` vs `Attached to Daemon`), active runner summary badge (`[green]● Listening[/]`, `[yellow]⚙ Building[/]`, `[cyan]↻ Recycling[/]`, `[red]✖ Offline[/]`), uptime, and live counter of **Minutes Saved**.
  2. **Main Left Pane — Active Job & Step Pipeline:**
     - Current repository, workflow name, job name, branch, short SHA, trigger actor, and elapsed timer.
     - Live `Table` of observed workflow steps with status icons (spinner for active, green check for passed, red cross for failed, dim dot for skipped) and per-step elapsed duration.
     - When idle, displays a clean "Listening for Jobs" state card showing subscribed repos/labels and last completed build summary.
  3. **Main Right Pane — Fleet, Host Telemetry & Recent Runs:**
     - Multi-runner status mini-table (when >1 runner is configured).
     - Host resource gauges (`BarChart` or horizontal progress bars for CPU %, RAM %, and `_work` Disk Free % with yellow/red warning thresholds).
     - Compact recent-builds table (last 5–8 runs: status icon, repo/job, duration, relative time).
  4. **Bottom Pane — Live Output & Diagnostics Stream:**
     - Color-coded rolling tail of secret-redacted stdout, stderr, and parsed step markers, pinned to the bottom unless paused.
     - Filter indicators (`ALL` vs `WARN/ERR`) and `[PAUSED]` badge when frozen for inspection.
  5. **Footer Hotkey Bar (1 line):**
     - Non-blocking `Console.KeyAvailable` input loop supporting:
       - `[Q]` Quit (or Detach if attached to daemon)
       - `[P]` Pause / Resume live log scrolling
       - `[F]` Cycle log filter (`All` / `Errors & Warnings`)
       - `[H]` Toggle expanded History & Stats overlay pane
       - `[N]` Cycle focused runner (when managing multiple runners)
       - `[R]` Gracefully restart idle runner
       - `[?]` Toggle keyboard shortcuts help pane

## 5. Quality, Testing & Open-Source Release Standards

1. **Automated Tests (`tests/BuildPane.Tests`):**
   - xUnit test suite using `TimeProvider` (`FakeTimeProvider`) for deterministic timing/uptime tests.
   - Parser tests with realistic `actions/runner` stdout transcripts and `_diag/Worker_*.log` fixtures (including Windows & Linux paths, multi-step jobs, cancelled jobs, and failures).
   - `SecretRedactor` unit tests covering PATs, `::add-mask::`, and Bearer tokens.
   - `HookManager` tests verifying idempotent installation, pre-existing hook chaining, clean uninstall restoration, and guaranteed exit-code `0` behavior.
   - `Spectre.Console.Testing` (`TestConsole`) snapshot/rendering tests verifying the `LiveDisplay` layout renders without exceptions across narrow (80x24) and wide (160x45) terminal dimensions.
   - SQLite history & minutes-saved calculation tests.
2. **GitHub Actions CI/CD & Distribution (`.github/workflows/`):**
   - `ci.yml`: Build and run all tests across `ubuntu-latest`, `windows-latest`, and `macos-latest`.
   - `release.yml`: On version tags (`v*`), pack and publish the `.NET` Global Tool (`BuildPane`) and upload self-contained single-file binaries (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`) with SHA-256 checksums to GitHub Releases.
3. **Open-Source Repo Polish:**
   - `LICENSE` (MIT, copyright Brian Swiger / `swigerb`).
   - `README.md` opening with the BuildPane tagline (*"All the build panes. None of the build pain."*), clear quickstart (`dotnet tool install -g BuildPane`, `buildpane init`, `buildpane watch`), architecture overview, Windows/macOS/Linux startup instructions, security guidance (private repos vs. public repos), and a placeholder section for terminal screenshots/GIFs.
   - `SECURITY.md` and `CONTRIBUTING.md`.

## 6. Suggested Squad Team Roles & Phased Execution Plan

- **Architect / Lead:** Define solution structure, core domain contracts, IPC protocol, security model, and review PRs.
- **Runner & Diagnostics Engineer:** Implement `RunnerDownloader`, `RunnerRegistrar`, `RunnerSupervisor`, `HookManager`, `DiagnosticsParser`, and `SecretRedactor`.
- **Spectre UI & CLI Engineer:** Implement `Spectre.Console.Cli` commands, `init` wizard, responsive `LiveDisplay` multi-pane dashboard, non-blocking hotkey controller, and `doctor`/`stats`/`history` views.
- **Platform & Startup Engineer:** Implement Windows/macOS/Linux startup managers (interactive & background daemon modes), IPC bridge, and cross-platform host metrics sampler.
- **QA & Release Engineer:** Build fixture-driven unit/integration tests, `Spectre.Console.Testing` render tests, cross-platform GitHub Actions CI/Release workflows, and open-source documentation.

### Delivery Milestones
1. **Phase 1 — Foundation & Runner Core:** Solution scaffold, config/SQLite store, `RunnerDownloader`, `RunnerRegistrar`, `RunnerSupervisor`, `SecretRedactor`, and `HookManager` + unit tests.
2. **Phase 2 — LiveDisplay Dashboard & CLI:** Complete `Spectre.Console` `LiveDisplay` layout, `_diag` parser integration, hotkeys, `init`, `watch`, `status`, `history`, `stats`, and `doctor` + `TestConsole` render tests.
3. **Phase 3 — Daemon IPC & OS Startup:** Background daemon mode, Named Pipe / Unix Domain Socket live attach, and `startup enable|disable|status` for Windows (interactive + background), macOS (`launchd`), and Linux (`systemd --user`).
4. **Phase 4 — Release Hardening:** Cross-platform CI matrix, single-file release packaging, NuGet global tool metadata, `README.md`, `SECURITY.md`, and end-to-end verification.

Start by proposing the exact repository layout, domain contracts, and Phase 1 implementation plan, then begin building Phase 1 with full tests passing. Use Claude Opus 5.6 for the Lead of Squad and MAI Code 2.1 for all other developers, testers, and scribe. Make sure to use the latest versions of all dependencies, including Squad. Keep the README clean, clear, succinct, with only shipped features and not a diatribe of history. Fully test the solution end-to-end and make sure to write useful unit tests.
