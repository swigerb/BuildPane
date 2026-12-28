# Squad Decisions

## Active Decisions

No decisions recorded yet.

## Governance

- All meaningful changes require team consensus
- Document architectural decisions here
- Keep history focused on work, decisions focused on direction

### 2026-12-23: Models
**By:** swigerb
**What:** Lead uses claude-opus-5.6. Every other member, including the Scribe, uses mai-code-2.1.

### 2026-12-23: Product boundary
**By:** swigerb
**What:** The shipped application, its package and its user docs contain no Squad dependency, branding or reference.

### 2026-12-23: Dependencies
**By:** swigerb
**What:** Use the latest stable version of every dependency, pinned centrally. No prereleases.

### 2026-12-23: Documentation
**By:** swigerb
**What:** README stays clean and succinct and lists only shipped features, with no project history.

### 2026-12-23: Design review and work plan

**By:** Lead. **Date:** 2026-12-23. **Reference:** `docs/architecture.md` (behavior), `src/BuildPane.Core` (contracts).

Everything marked *source* was read in `actions/runner` v2.339.1; *tested* was run on this Windows machine.

#### Decisions

1. **Launch `bin/Runner.Listener run` directly**, not `run.cmd`/`run.sh`; the wrappers turn exit codes 1, 5 and unknown into 0. Restart rules are in the architecture doc. (source)
2. **Drain means wait, then interrupt.** Any signal makes the listener cancel its job. (source) Windows: `CreateNewProcessGroup` plus `GenerateConsoleCtrlEvent(CTRL_BREAK)`; this works with redirected output, with an inherited console and with a hidden one, and the parent does not receive it. (tested) `Process.Signal` supports only SIGKILL on Windows. Unix: `StartDetached` plus SIGINT to the listener pid.
3. **A Windows daemon needs a console.** Start it with `CreateNoWindow` (hidden console), never `StartDetached`.
4. **Hooks go in each runner's `.env`**, which overrides process env. `.ps1` on Windows, `.sh` elsewhere. BuildPane's own telemetry is fail-open, but chained user hooks preserve their exit codes by default (including missing hooks); `hooks.ignoreChainedHookExitCode` defaults to false and can opt out. Chained failures are printed to the job log, and `HookStatus.Message` reports the effective policy. Supervision start and runner update refresh only exact BuildPane-owned scripts, preserving originals and external edits. (source for `.env` and extensions)
5. **No whitespace in runner or hook paths.** The runner formats `bash -e {0}` without quotes. (source) So macOS uses `~/.buildpane/{runners,hooks}`, not Application Support.
6. **PowerShell execution policy:** the runner does not override it for hooks. (source) If `pwsh` is absent and the effective policy is Restricted or AllSigned, report `Unsupported` and do not install, since a blocked hook fails the job.
7. **SHA-256** comes from the asset `digest`, else the release-notes marker. Mismatch or absence stops installation. Both exist and agree for all six RIDs today.
8. **Tokens** go through `ACTIONS_RUNNER_INPUT_TOKEN`, which the listener masks and removes from its environment. (source) Never a command-line argument.
9. **Windows registration** calls `bin\Runner.Listener.exe configure|remove` directly to avoid batch-file quoting. Unix uses `config.sh`, which writes `.env` and `.path`.
10. **Job result** comes from the listener's stdout; the worker log is the fallback. Hooks supply metadata only.
11. **Step output and annotations** come from `_diag/pages/{timeline}_{jobId}_{n}.log`, not the worker log. The writer does not flush per line, so output is chunked.
12. **Ephemeral recycling without `gh`** ends in `NeedsRegistration` with no retry loop.
13. **One supervisor per home** through an OS file lock, plus one per runner directory. `watch` attaches or supervises locally. `start` makes sure a daemon runs; `start --watch` then attaches.
14. **`buildpane stop [--force]` is added.** The PRD does not list it, but `start` launches a daemon that needs an off switch.
15. **Minutes saved** use configurable 1 / 2 / 10 multipliers (Linux / Windows / macOS); the published GitHub prices give slightly different ratios. Public repositories and skipped jobs count 0.
16. **Single-file, untrimmed, no AOT**, because Spectre.Console.Cli needs reflection. Win-x64 publish, `dotnet pack` and tool install ran. (tested)
17. **Tests use xUnit v3 on Microsoft.Testing.Platform**, selected in `global.json`. No VSTest packages.
18. **No DI in libraries.** Only `BuildPane.Cli` uses the container.

#### Rules for parallel work

- Edit only files you own. Core contracts (`Models/`, `Abstractions/`, `Ipc/`, `Serialization/`), build files and `docs/architecture.md` belong to Lead. If a contract is wrong, write `.squad/decisions/inbox/{name}-contract-{slug}.md`, with the exact change needed, and continue with the rest.
- Project files need no edits; new `.cs` files are picked up automatically.
- Use your own output directory, so parallel builds do not lock each other's files:
  `dotnet build src/BuildPane.Runner --artifacts-path artifacts/{name}`
  `dotnet test --project tests/BuildPane.Tests --artifacts-path artifacts/{name} --filter-class "BuildPane.Tests.Runner.*"`
- The test project is shared: a file that does not compile blocks everyone. Build your source project first and save test files complete. If someone else's file breaks the build, wait and retry; do not edit it.
- Depend on interfaces. Write small private fakes inside your own test files.
- `.gitignore` hides `*.log`, `*.env`, `[Ll]og/`, `[Oo]ut/`, `publish/`, `Backup*/` and `[Rr]elease/`. Name fixtures `*.log.txt` and avoid those folder names.
- Tests use a unique directory below `AppContext.BaseDirectory` as home and never touch real startup entries, `gh` or GitHub.
- Implementation classes are `public sealed` unless listed as internal. `BuildPane.Tests` can see internals.

#### Phase 1: Runner

Paths below `src/`. Namespaces follow folders.

| File | Class and constructor |
| --- | --- |
| `BuildPane.Core/Configuration/AppPaths.cs` | `AppPaths(string? home = null)`; null reads `BUILDPANE_HOME`, then platform defaults |
| `BuildPane.Core/Configuration/JsonConfigStore.cs` | `JsonConfigStore(IAppPaths paths)` |
| `BuildPane.Core/Configuration/ConfigValidator.cs` | `static IReadOnlyList<string> Validate(BuildPaneConfig config)` |
| `BuildPane.Core/Redaction/SecretRedactor.cs` | `SecretRedactor()` |
| `BuildPane.Core/Logging/LogHub.cs` | `LogHub(ISecretRedactor redactor, TimeProvider time, int capacity = 2000)` |
| `BuildPane.Core/History/SqliteRunHistoryStore.cs` | `SqliteRunHistoryStore(IAppPaths paths)` |
| `BuildPane.Core/History/MinutesEstimator.cs` | `MinutesEstimator(OSPlatform? platform = null)`; null means this machine |
| `BuildPane.Runner/Processes/ProcessRunner.cs` | `ProcessRunner()` |
| `BuildPane.Runner/Processes/ManagedProcess.cs`, `ConsoleInterrupt.cs` | internal |
| `BuildPane.Runner/GitHub/GitHubClient.cs` | `GitHubClient(IProcessRunner processes, HttpClient http, ISecretRedactor redactor)` |
| `BuildPane.Runner/Distribution/RunnerDownloader.cs` | `RunnerDownloader(HttpClient http, IAppPaths paths, string? runtimeId = null)` |
| `BuildPane.Runner/Distribution/SafeExtractor.cs` | internal static |
| `BuildPane.Runner/Registration/RunnerRegistrar.cs` | `RunnerRegistrar(IProcessRunner processes, ISecretRedactor redactor)` |
| `BuildPane.Runner/Hooks/HookManager.cs` | `HookManager(IAppPaths paths, IProcessRunner processes)` |
| `BuildPane.Runner/Hooks/HookScripts.cs`, `RunnerEnvFile.cs` | internal |
| `BuildPane.Runner/Hooks/HookEventReader.cs` | `HookEventReader(IAppPaths paths, TimeProvider time)` |
| `BuildPane.Runner/Diagnostics/DiagnosticsParser.cs` | `DiagnosticsParser()` |
| `BuildPane.Runner/Diagnostics/WorkerLogParser.cs` | internal |
| `BuildPane.Runner/Diagnostics/DiagnosticsTailer.cs` | `DiagnosticsTailer(IDiagnosticsParser parser, TimeProvider time)` |
| `BuildPane.Runner/Supervision/SupervisorServices.cs` | `record SupervisorServices(IProcessRunner Processes, IDiagnosticsParser Parser, IDiagnosticsTailer Tailer, IHookEventReader HookEvents, IRunnerRegistrar Registrar, IGitHubClient GitHub, IRunHistoryStore History, IMinutesEstimator Minutes, ILogHub Log, ISecretRedactor Redactor, ISupervisorLock Lock, IAppPaths Paths, TimeProvider Time)` |
| `BuildPane.Runner/Supervision/RunnerSupervisor.cs` | `RunnerSupervisor(RunnerProfile profile, MinuteMultipliers multipliers, SupervisorServices services)` |
| `BuildPane.Runner/Supervision/RunnerFleet.cs` | `RunnerFleet(IConfigStore config, SupervisorServices services)` |
| `BuildPane.Runner/Supervision/SupervisorLock.cs` | `SupervisorLock(IAppPaths paths)` |
| `BuildPane.Runner/Supervision/LocalDashboardSource.cs` | `LocalDashboardSource(IRunnerFleet fleet, IHostMetricsProvider metrics, IRunHistoryStore history, ILogHub log, BuildPaneConfig config, string version, TimeProvider time)`, plus `Task StartAsync(CancellationToken)`. `Shutdown` stops the fleet, then completes `Completion`; the host exits on that. |
| `BuildPane.Runner/Provisioning/RunnerManager.cs` | `RunnerManager(IConfigStore config, IRunnerDownloader downloader, IRunnerRegistrar registrar, IGitHubClient github, IHookManager hooks, ISupervisorLock supervisorLock, IAppPaths paths)` |

Build in this order so that others get usable pieces early: AppPaths, SecretRedactor, LogHub, config, history, minutes; then ProcessRunner, parser, hooks, downloader, registrar; then supervisor, fleet, dashboard source, manager.

Details the interfaces do not carry:

- Register recycled ephemeral runners with `replace: true`.
- Remove `GH_TOKEN`, `GITHUB_TOKEN` and `ACTIONS_RUNNER_INPUT_*` from the listener's environment; set `ACTIONS_RUNNER_RETURN_VERSION_DEPRECATED_EXIT_CODE=1`.
- Set `KillOnParentExit` on Windows only. On Linux it follows the creating *thread*, which a thread pool can end.
- Watch stderr for `registration has been deleted from the server` and `no longer exists on the server`; both mean `RegistrationLostSignal`.

**Tests, owned by Runner:** `tests/BuildPane.Tests/Core/{AppPaths,JsonConfigStore,SecretRedactor,LogHub,SqliteRunHistoryStore,MinutesEstimator}Tests.cs` and `tests/BuildPane.Tests/Runner/{ProcessRunner,GitHubClient,RunnerDownloader,SafeExtractor,RunnerRegistrar,HookManager,HookEventReader,DiagnosticsParser,DiagnosticsTailer,RunnerSupervisor,RunnerFleet,SupervisorLock,LocalDashboardSource,RunnerManager}Tests.cs`.

#### Phase 2: UI

All below `src/BuildPane.Cli/`.

| File | Class and constructor |
| --- | --- |
| `Program.cs` | yours from now on; keep `--version` working |
| `Composition/ServiceRegistration.cs` | `static IServiceCollection AddBuildPane(this IServiceCollection services)`, the only place that creates concrete types |
| `Composition/TypeRegistrar.cs` | Spectre adapter |
| `Composition/SupervisionHost.cs` | `SupervisionHost(ISupervisorLock supervisorLock, IRunnerFleet fleet, LocalDashboardSource source)`; lease, fleet and signals, shared by `watch` and `daemon` |
| `Composition/DaemonLauncher.cs` | `DaemonLauncher(IProcessRunner processes, IRunnerBridge bridge, ISupervisorLock supervisorLock, LaunchCommand launch)` |
| `Commands/{Watch,Start,Stop,Daemon,Init,RunnerAdd,RunnerList,RunnerRemove,RunnerUpdate,Status,History,Stats,StartupEnable,StartupDisable,StartupStatus,Doctor}Command.cs` | one command each; dependencies through the constructor, `IAnsiConsole` included |
| `Dashboard/DashboardApp.cs` | `DashboardApp(IAnsiConsole console, IDashboardSource source, IKeyReader keys, TimeProvider time)` |
| `Dashboard/DashboardView.cs` | `static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int width, int height, DateTimeOffset now)`; pure, so tests can render it |
| `Dashboard/{DashboardViewState,HotkeyController,LogBuffer,IKeyReader,ConsoleKeyReader}.cs` | view state and input |
| `Dashboard/Panes/{Header,Job,Fleet,Log,Footer,History,Help}Pane.cs` | one pane each |
| `Dashboard/PlainTextStreamer.cs` | `PlainTextStreamer(TextWriter output, IDashboardSource source, bool json)`; used by `--no-tui`, redirected output and `daemon` |
| `Doctor/{IDoctorCheck,DoctorRunner}.cs`, `Doctor/Checks/*.cs` | diagnostics |

Escape all runner text with `Markup.Escape`. Commands print `BuildPaneException.Message` and return 1.

**Tests, owned by UI:** `tests/BuildPane.Tests/Cli/*Tests.cs`, including rendering at 80x24 and 160x45.

#### Phase 3: Platform

All below `src/BuildPane.Platform/`.

| File | Class and constructor |
| --- | --- |
| `Metrics/HostMetricsProvider.cs` | `HostMetricsProvider(TimeProvider time)` |
| `Metrics/{Windows,Linux,MacOs}MetricsReader.cs` | internal |
| `Ipc/RunnerBridge.cs` | `RunnerBridge(IAppPaths paths, string appVersion, TimeProvider time)` |
| `Ipc/{BridgeServer,BridgeClientSource,BridgeTransport,FrameCodec}.cs` | internal; `FrameCodec` works on any `Stream` |
| `Startup/WindowsStartupManager.cs` | `WindowsStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch)` |
| `Startup/MacOsStartupManager.cs` | `MacOsStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch, string? userHome = null)` |
| `Startup/LinuxStartupManager.cs` | `LinuxStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch, string? userHome = null)` |
| `Startup/StartupManagerFactory.cs` | `static IStartupManager Create(IProcessRunner processes, IAppPaths paths, LaunchCommand launch)` |

- Windows: use Task Scheduler XML with a logon trigger, least privilege, no execution time limit and no battery restrictions; the defaults stop a task after 3 days or on battery. Interactive runs `wt.exe` or `conhost.exe` with `buildpane start --watch`. Background runs `buildpane daemon` directly under hidden `conhost.exe --headless`; the registered task stays with the daemon.
- systemd: `ExecStart=… daemon`, `KillMode=mixed`, `TimeoutStopSec=45`. `systemd --user` starts at login; starting at boot needs `loginctl enable-linger`, which `startup status` should mention.
- launchd: `ExitTimeOut` 45, `RunAtLoad`. Interactive mode is Windows-only; elsewhere throw `BuildPaneException` naming `--mode background`.
- Pass `BUILDPANE_HOME` on to the registered command when it is set.

**Tests, owned by Platform:** `tests/BuildPane.Tests/Platform/{HostMetricsProvider,FrameCodec,RunnerBridge,WindowsStartupManager,MacOsStartupManager,LinuxStartupManager}Tests.cs`. Startup tests check generated content and commands through a fake `IProcessRunner`.

#### Tester

- `tests/BuildPane.Tests/Fixtures/**`: stdout transcripts (`stdout/*.txt`) and worker logs (`worker/*.log.txt`) for Windows and Linux covering success, failure, cancellation, skipped and repeated steps, multi-line messages, self-update and reconnect. Runner's parser tests use small inline strings instead.
- `tests/BuildPane.Tests/Integration/TranscriptTests.cs`: fixtures through the parser.
- `tests/BuildPane.Tests/Integration/HookExecutionTests.cs`: runs generated scripts in real shells, including chaining, failures and an unwritable queue.
- `tests/BuildPane.Tests/Integration/SupervisionTests.cs`: a fake listener process through drain, crash, self-update and recycling.
- `tests/BuildPane.Tests/Integration/DaemonAttachTests.cs`: `LocalDashboardSource` through `RunnerBridge` to a client, including secrets never crossing the wire.
- `tests/BuildPane.Tests/Integration/CliTests.cs`: runs the built executable with an isolated `BUILDPANE_HOME`.
- `tests/BuildPane.FakeListener/`: a small console project imitating the listener. Tester creates it and may edit `BuildPane.slnx` and `BuildPane.Tests.csproj` to add it.
- Phase 4: `.github/workflows/{ci,release}.yml`, `README.md`, `SECURITY.md`, `CONTRIBUTING.md`.

`tests/BuildPane.Tests/Core/ContractSerializationTests.cs` belongs to Lead.

#### Order

| When | In parallel |
| --- | --- |
| Now | **Runner** (all of Phase 1), **Platform** (all of Phase 3), **UI** (dashboard, panes, hotkeys, plain text, doctor framework against fake `IDashboardSource`), **Tester** (fixtures, fake listener) |
| After Runner and Platform | **UI** composition and commands; **Tester** transcript, hook, supervision and attach tests |
| After UI | **Tester** CLI tests, workflows and documentation; **Lead** review |

#### Not verified

- Signals and sessions on Linux and macOS at runtime; only the .NET sources and documentation were read.
- A real registration or job. Formats come from the runner's source, not from captured logs.
- That an empty `Step result:` means success, and how quickly `_diag/pages` is flushed; both are inferred from source.
- Whether a daemon started by a finished scheduled task survives, and the systemd and launchd stop settings.
- Single-file publishing for the other five platforms.

### 2026-12-23: Sessions and pull requests
**By:** swigerb
**What:** Each member works in its own visible app session with its own worktree and branch, and delivers through pull requests that are merged as soon as they are ready. This replaces the shared-worktree rules in the design's "Rules for parallel work"; file ownership still applies.

- Branch from `origin/main`. Keep pull requests focused; rebase or merge `origin/main` before asking for a merge.
- The Coordinator merges, after a green Release build and tests (and green CI once `ci.yml` exists) and the Lead's review. Authors do not merge their own pull requests.
- Commit with the repository's configured noreply address; GitHub rejects private addresses.
- `.squad/decisions/inbox/` is not tracked, so put team-relevant decisions in the pull request description.

### 2026-12-23: Managed service recovery and runner cleanup
**By:** Scribe (verified against merged implementation)

- Linux and macOS services restart only after failure, not after a clean stop. Linux uses `Restart=on-failure`, `RestartSec=10`, no start limit (`StartLimitIntervalSec=0`), and excludes invalid-configuration exit `78`. macOS uses `KeepAlive/SuccessfulExit=false` and a 10-second `ThrottleInterval`; invalid configuration exits `0` because launchd cannot exclude an exit status. The error is logged; fix configuration and start the service again.
- A service-started daemon beside an already running daemon waits and discards its logs. Only the explicit shutdown reason exits successfully; a disconnect, unexpected exit or error exits nonzero so the service can take over. Linux also retries when a local `watch` holds supervision, then takes over after it closes.
- `BUILDPANE_SERVICE` identifies a managed daemon but is removed from listener environments so it does not leak to runner processes.
- `runner remove` clears read-only attributes, never follows a link outside the installation folder (it removes the link itself), and tolerates already-removed paths so removal can be retried. Only directories owned by BuildPane are deleted.
- Job log lines lose the runner's own timestamp after it is parsed; only the one separator space is removed, so message indentation remains intact. Leading byte-order marks are also removed.

### 2026-12-24: Release and hosted testing
**By:** Scribe (verified against workflows and real-job tests)

- Release rehearsals (pull requests and manual dispatches) never publish. Only a `v*` tag on `main` creates a GitHub Release; a hyphen marks a prerelease. NuGet is published last, after GitHub assets are verified, and only when configured.
- Real GitHub job tests use a separate private repository via `E2E_REPOSITORY`; never store the owner's personal `gh` token as the `E2E_TOKEN` secret. They register real runners and use a dedicated credential.
- Hosted startup tests do not prove a macOS login or reboot, or a Windows reboot. They exercise macOS `launchd` bootstrap, Windows RDP login and Linux login/reboot; do not run these scripts on a personal PC.

### 2026-12-27: Claude joins Copilot as a Squad client
**By:** swigerb (recorded by Claude)

- `squad upgrade --client copilot,claude` (CLI 2.0.0) added the Claude files. Copilot keeps its models. The optional `squad-*` and `sync-squad-labels` workflows it creates were not kept; remove them again after an upgrade.
- An upgrade also replaces the customized `git-workflow` skill, even when it reports that nothing changed. Restore `.github/skills/git-workflow/SKILL.md` and `.squad/templates/skills/git-workflow/SKILL.md` from git, delete the `*.local-backup` files, then run `squad client sync`.
- Claude only: Opus 5.6 for the coordinator and Lead, Sonnet 5.6 for developers and testers, Haiku for the Scribe and documentation. `CLAUDE.md` and `.claude/settings.json` hold these.
- `.github/copilot-instructions.md` holds the rules both clients share; `CLAUDE.md` imports it.
- Claude's skills are generated from `.squad/templates/skills/`. Change `git-workflow` there and in `.github/skills/` together, then run `squad client sync`.

### 2026-12-27: Only dev and main
**By:** swigerb (recorded by Claude)
**What:** Development lands on `dev` and reaches `main` only through a reviewed pull request. Agents may merge into `dev` after checks and an independent review pass. This replaces the branch, worktree, pull request and merge rules in "Sessions and pull requests" of 2026-12-23; its rule on the noreply commit address still applies. The rules are in `.github/copilot-instructions.md`. The `main` ruleset requires the `independent-review` status that `review-gate.yml` sets, because one account owns every pull request and GitHub doesn't let authors approve their own.

### 2026-12-27: Claude may merge dev into main
**By:** swigerb (recorded by Claude)
**What:** Claude may merge pull requests from `dev` to `main` once checks and an independent review of the exact commit pass. Releases stay with the owner.

### 2026-12-27: Brian is the only contributor
**By:** swigerb (recorded by Claude)
**What:** GitHub must show only `swigerb` as a contributor. AI clients commit with the owner's identity and add no co-author, session, or "Generated with" lines. The rule is in `.github/copilot-instructions.md`, and `attribution` in `.claude/settings.json` turns off Claude Code's defaults. A Squad upgrade can bring back the Copilot co-author lines in `.squad/templates/issue-lifecycle.md` and `.squad/templates/skills/pr-review-response/SKILL.md`; remove them again, then run `squad client sync`.

### 2026-12-28: macOS checks don't block merges when no Mac is free
**By:** swigerb (recorded by Claude)
**What:** macOS checks still run, but one that GitHub leaves queued or cancels because no Mac is free doesn't block a merge into `dev` or `main`. One that runs and fails is a real bug and is fixed first. The `main` ruleset requires only the Linux and Windows builds and `independent-review`. This narrows "once checks pass" in the 2026-12-27 decisions.
