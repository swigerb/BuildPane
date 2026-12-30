# Architecture

BuildPane installs, supervises and visualizes GitHub's official [`actions/runner`](https://github.com/actions/runner) on a developer machine. It never replaces or patches the runner; it starts it, reads what it prints, and reads its diagnostics.

## Projects

| Project | Contains | May reference |
| --- | --- | --- |
| `BuildPane.Core` | Records, interfaces, IPC messages, configuration, history, redaction | nothing in this repository |
| `BuildPane.Runner` | Download, registration, hooks, log parsing, process supervision | Core |
| `BuildPane.Platform` | Host metrics, daemon IPC, OS startup, desktop notifications | Core |
| `BuildPane.Cli` | Commands, dashboard, composition root (`buildpane`) | all |

Runner and Platform never reference each other. They meet through interfaces in `BuildPane.Core.Abstractions`, and only the CLI creates concrete types. Operating system calls sit behind those interfaces and `OperatingSystem.Is*()` guards.

## Data flow

```text
Runner.Listener stdout/stderr ─┐
_diag/Worker_*.log ────────────┼─► RunnerSupervisor ─► RunnerState ─┐
_diag/pages (step output) ─────┤          │                         │
job hook event files ──────────┘          ├─► ILogHub (redacts) ────┤
                                          └─► IRunHistoryStore ─────┤
host metrics ───────────────────────────────────────────────────────┤
                                                                    ▼
                                                           IDashboardSource
                                                 in process ┌───────┴───────┐ daemon
                                                       dashboard      IRunnerBridge ─► dashboard
```

The dashboard depends only on `IDashboardSource`: an immutable `DashboardSnapshot` to poll and a stream of `LogEntry`. It cannot tell whether runners live in its own process or in a daemon, except through `DashboardMode`. Snapshots are replaced as a whole and never mutated, so a single render thread needs no locks.

## Contracts

| Interface | Responsibility |
| --- | --- |
| `IAppPaths`, `IConfigStore`, `IRunHistoryStore` | Files, `config.json`, SQLite history |
| `ISecretRedactor`, `ILogHub` | Redaction, and the single entry point for log text |
| `IMinutesEstimator` | Minutes saved |
| `IProcessRunner`, `IManagedProcess`, `IProcessPipe` | Every child process; `ProgramPath` finds the ones started by name |
| `IGitHubClient` | `gh` status, runner tokens, runner labels, repository visibility |
| `IRunnerDownloader`, `IRunnerRegistrar`, `IRunnerManager` | Provisioning steps and the add/remove/update operations built on them |
| `IRunnerImporter` | Reading and taking over a runner that was installed without BuildPane |
| `IHookManager`, `IHookEventReader` | Hook scripts and their event queue |
| `IDiagnosticsParser`, `IDiagnosticsTailer` | Runner output and `_diag` files |
| `IRunnerSupervisor`, `IRunnerFleet`, `ISupervisorLock` | One runner, all runners, and exclusivity |
| `IHostMetricsProvider`, `IRunnerBridge`, `IStartupManager` | Platform services |
| `IDesktopNotifications` | Notifications of the operating system's desktop |
| `IDashboardSource` | What user interfaces consume |
| `IMachineConnector` | A dashboard source for the daemon of another machine |
| `IWorkflowsClient` | Workflows that can be started by hand, and starting them |
| `IBuildsClient` | Workflow runs and jobs on GitHub, and rerun and cancel |

## Files on disk

| | Windows | Linux | macOS |
| --- | --- | --- | --- |
| `config.json` | `%APPDATA%\BuildPane` | `$XDG_CONFIG_HOME/buildpane` (`~/.config/buildpane`) | `~/Library/Application Support/BuildPane` |
| Data | `%LOCALAPPDATA%\BuildPane` | `$XDG_DATA_HOME/buildpane` (`~/.local/share/buildpane`) | `~/Library/Application Support/BuildPane` |
| `runners/`, `hooks/` | in Data | in Data | `~/.buildpane` |
| Unix socket | – | `$XDG_RUNTIME_DIR/buildpane`, else `run/` in Data | `~/.buildpane/run` |

```text
<data>/
  history.db           SQLite
  downloads/           verified runner archives
  events/<runner-id>/  hook events waiting to be read
  state/               locks, saved hook settings, listener process ids
  logs/                daemon.log: BuildPane and the listeners; jobs.log: job output (redacted, 1 MB and one older file each)
<runners>/<runner-id>/ one complete runner installation
<hooks>/<runner-id>/   generated hook scripts
```

`BUILDPANE_HOME` moves everything below one directory. On Unix these directories are created with mode `0700`. Runner and cleanup locks default to `%LOCALAPPDATA%\BuildPane\locks` on Windows (the corresponding local application-data directory on Unix), shared across homes to protect the same installation. `BUILDPANE_RUNNER_LOCK_DIRECTORY` overrides that directory with an absolute path for isolated runs; processes using the same installations must share it.

`settings.logBufferLines` controls how many recent log lines the daemon and dashboard retain (default `2000`). `buildpane history` defaults to the latest `50` matching runs; `buildpane stats` and the dashboard summary include all matching retained history. Both commands accept `--limit` to select only the newest matching runs.

**Runner and hook paths must not contain whitespace.** The runner passes script paths to bash unquoted (`bash -e {path}`), so a space breaks every bash step and hook. That is why macOS uses `~/.buildpane` for them. If the default still contains whitespace, for example because of a Windows user name, setup asks for another directory (`settings.runnersDirectory`). A hook path containing whitespace or a quote is reported as `Unsupported` instead of being installed.

## Installing a runner

1. Read the latest release and select the asset `actions-runner-{rid}-{version}.zip` or `.tar.gz`.
2. Determine its SHA-256: the release asset's `digest`, or the `BEGIN SHA {rid}` marker in the release notes when there is no digest. If both exist and differ, or neither exists, installation stops.
3. Download to a temporary name, hash, compare, and only then rename to the final name. Cached archives are hashed again before use.
4. Extract into an empty directory. Absolute paths, `..`, and links whose target leaves the directory abort the extraction. Only files, directories and symbolic or hard links are accepted.
5. Register, then install the job hooks, then save the profile. A failure undoes earlier steps.

On Unix, registration runs `config.sh`, which also prepares the runner's `.env` and `.path` files. On Windows it runs `bin\Runner.Listener.exe configure` directly, as `config.cmd` does, because passing user input through a batch file is not safe. Names, labels and targets are validated in both cases.

Removal unregisters before uninstalling hooks. If getting a removal token or unregistering fails, the configured runner keeps its hooks.

### Several runners

`RunnerBatch` calls `IRunnerManager.AddAsync` once per runner, one after the other, so each runner is complete or rolled back by itself. Questions and warnings for all targets come before the first download. `RepositoryDiscovery` behind `buildpane runner discover` reads the workflow folders of 25 repositories per GraphQL request, because code search leaves out forks and allows few searches a minute. `WorkflowRunners` looks at `runs-on` line by line instead of parsing YAML. Labels from workflow files are only offered when they consist of letters, digits, `-`, `_` and `.`.

### Importing a runner

`runner import` reads `.runner` in the given folder and never opens `.credentials` or `.credentials_rsaparams`. That file does not contain the labels, so they come from GitHub or the user. The import is refused when:

- the folder's path contains whitespace,
- the folder has a `.service` file, which the runner's own service setup leaves there on every system, even while the service is stopped. The service would start a second listener, so it has to be uninstalled;
- a listener is running from the folder, or another BuildPane home supervises it;
- the runner is registered to an enterprise, which BuildPane does not support.

Hooks are installed before the profile is saved, and a failure restores the original ones. `state/<runner-id>.owned` contains the path of a folder that BuildPane created. Only that folder is deleted on removal, so an imported folder stays. An update of an imported runner replaces the runner's files and keeps the others.

## Supervising a runner

BuildPane starts `bin/Runner.Listener run` directly, not `run.cmd` or `run.sh`. Those scripts replace most exit codes with 0 and restart the listener themselves, which would hide failures and get in the way of draining. BuildPane implements their restart rules instead:

| Exit code | Meaning | Reaction |
| --- | --- | --- |
| 0 | Stopped, ephemeral job done, or registration deleted during a session | `Stopped`; `Recycling` for an ephemeral runner that ran a job; `NeedsRegistration` if the output said the registration is gone |
| 1 | Unrecoverable | `Faulted`; `NeedsRegistration` if the output said the registration is gone |
| 2 | Retryable | `BackingOff` |
| 3, 4 | Self-update | `Updating`: wait up to 30 s for `update.finished`, delete it, start again |
| 5 | Another session uses this registration | `Faulted` |
| 6 | The runner's configuration was refreshed. The listener normally handles this itself | `BackingOff`, which starts again after a second |
| 7 | Version too old | `Faulted`, suggesting `buildpane runner update` |
| other | Crash | `BackingOff` |

A runner that is paused or stopped cannot update itself, so BuildPane warns before code 7 happens. `RunnerSupportReader` reads the version from `Runner.Listener.dll` and asks GitHub when that version stops getting jobs (`GET /repos/{owner}/{repo}/actions/runners/deprecations/{version}`, or the same below `/orgs/{org}`), at most once a day for each version, or once an hour while it gets no answer. Answers are kept in `state/runner-support.json`. The process that supervises puts the dates of paused and stopped runners in `DashboardSnapshot.RunnerSupport`; from 7 days before the date, the dashboard, `status` and `doctor` show a warning. Without an answer nothing is shown.

Code 7 is only reported when `ACTIONS_RUNNER_RETURN_VERSION_DEPRECATED_EXIT_CODE=1`, which BuildPane sets. Exit code 0 from a persistent runner without a requested stop is a crash, unless the registration is gone. Backoff starts at 1 second, doubles up to 5 minutes with jitter, and resets after 5 minutes of healthy connection.

A deleted registration is recognized by its message, because the exit code depends on when the runner notices:

| When | stderr | Exit code |
| --- | --- | --- |
| Creating a session | `Failed to create a session. The runner registration has been deleted from the server, please re-configure. ...` or `The runner no longer exists on the server. Please reconfigure the runner.` | 1 |
| During a session | `The runner no longer exists on the server. Cleaning up local configuration.` | 0, after the runner has deleted its local configuration |

These messages have no timestamp. They and `Runner connect error` go to stderr; the other lines used here go to stdout. The supervisor must read both, and must not rely on the order of lines from different streams.

### States

| From | To | When |
| --- | --- | --- |
| `Stopped` | `Starting` | start |
| `Starting` | `Listening` | `Listening for Jobs` |
| `Listening` | `Busy` | `Running job:` |
| `Busy` | `Listening` | `completed with result:` on a persistent runner |
| `Busy` | `Recycling` | an ephemeral runner exits after its job |
| `Recycling` | `Starting` / `NeedsRegistration` | registered again / no token available |
| `Busy` | `Draining` | stop with drain, or restart |
| `Draining` | `Stopping` | the job completed |
| `Starting`, `Listening`, `Reconnecting`, `Busy`, `Draining` | `Stopping` | idle stop, or stop with cancel |
| `Stopping` | `Stopped` / `Starting` | exited / restart requested |
| `Listening` | `Reconnecting` and back | `Runner connect error` / `Runner reconnected.` |
| any live state | `Updating`, `BackingOff`, `NeedsRegistration`, `Faulted` | see exit codes |
| `BackingOff`, `Updating` | `Starting` | delay elapsed / update finished |
| `BackingOff`, `NeedsRegistration`, `Faulted` | `Starting` / `Stopped` | restart / stop |
| any state without a job | `Paused` | pause; an active job is drained first |
| `Paused` | `Starting` | resume |
| `Busy`, `Draining` | `Stopping`, then `Starting` | cancel one job; `Paused` or `Stopped` instead if a pause or stop is pending |

`Listening for Jobs` is printed once per session. It is not repeated after a job or after a connection problem during the session, so nothing may wait for it to leave `Busy` or `Reconnecting`. The runner can start a new session in the same process when GitHub changes its configuration, so a repeated line must be harmless.

A connection problem during a job leaves the state at `Busy`. The dashboard summarizes `Listening` as listening, `Busy` and `Draining` as building, `Recycling` as recycling, and `Stopped`, `BackingOff`, `NeedsRegistration` and `Faulted` as offline. `Paused` is counted separately.

A pause is stored as `paused` on the runner in `config.json`, so it survives restarts and can be changed while nothing is supervising. It differs from `enabled: false`, which removes the runner from supervision and from the dashboard. An active job drains before the runner pauses; `resume` can cancel a pending pause.

Quiet hours and battery rules use the same states without touching the file. The fleet works the rule out every second (`RunnerRules.Hold`), reads the battery every 10 seconds while a battery rule is set, and hands a `RunnerHold` to every supervisor. A runner is paused while the user or a rule wants it. `RunnerState.Hold` is only set when nobody but the rule does, and its text is the message of the state. Quiet hours compare instants, not clock times, so they cover both passes when clocks go back.

A local supervisor observes saved changes; a daemon also applies commands sent by attached dashboards and the CLI. Repeating resume retries a start that failed but leaves a working runner alone.

### Stopping without killing a job

Interrupting the listener makes it cancel its job, whatever the signal. A drain therefore sends nothing while a job runs: it waits for the `completed with result:` line and interrupts right after. GitHub can assign a new job in that short interval; that job is then canceled. Ephemeral runners exit on their own after one job, so draining them only means not registering again.

| | Windows | Linux, macOS |
| --- | --- | --- |
| Shielding from the terminal's Ctrl+C | new process group | new session (`StartDetached`) |
| Interrupting | `GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, group)` | `SIGINT` to the listener only |
| Requirement | shared console; a daemon has a hidden one | – |

Redirected output does not affect either mechanism. `Process.Signal` cannot be used on Windows, where it supports only `SIGKILL`, and `StartDetached` must not be, because it removes the console. If the listener has not exited 30 seconds after an interrupt, its process tree is killed. On Windows the listener also ends when BuildPane dies (`KillOnParentExit`). On Unix the listener's process id and start time are recorded, and a runner whose previous listener is still alive is reported as `Faulted` rather than started twice.

| Request | Effect |
| --- | --- |
| `Q` or first Ctrl+C with local runners, `buildpane stop` | drain |
| `C` in the dashboard, `buildpane runner cancel` | cancel that runner's job; the runner stays in service |
| second Ctrl+C, `buildpane stop --force`, `SIGTERM`, session end | cancel jobs |
| `Q` or Ctrl+C while attached | detach; nothing stops |

GitHub's API can cancel a whole run but not one job, so canceling one job interrupts its listener and starts it again. The request names the job it was made for, and is refused if the runner has moved on to another one. The job is recorded as `Canceled` even if the listener had to be killed, which happens after 60 seconds here. To the workflow this looks like a runner shutdown: GitHub can show the job as failed instead of canceled, and steps with `if: always()` may not run. To cancel with GitHub's own semantics, cancel the run there.

An interrupted ephemeral listener keeps its local configuration, so BuildPane removes that once the listener has exited, also when a pause or stop follows, and registers again on the next start. For `runner remove` it leaves the configuration in place, because unregistering on GitHub needs it; if the removal is called off, the configuration goes before the next start.

### Following the configuration

The supervising process reads `config.json` every second and makes its runners match it. All of this is driven by the file, so it works the same for a daemon and a local `watch`, and other runners are not touched.

| Change | Effect |
| --- | --- |
| Runner added, or `enabled` set to `true` | hooks are refreshed and the runner starts |
| `enabled` set to `false`, or the runner deleted from the file | drain, then the runner leaves the dashboard |
| `paused` changed | see [States](#states) |
| Name, target, folder, labels or another setting changed | drain, then start again with the new settings |
| `removing` set by `runner remove` | drain, or cancel the job with `--force`, then the runner leaves the dashboard |
| `id` changed | the old runner drains, then the new one starts in the same folder |
| Changed back while the runner drains | the job finishes, then the runner starts again |

If the file is invalid or missing, the problem is logged once and the current runners stay as they are.

`runner remove` first checks that it can get a removal token. It then sets `removing` on the runner and waits for its lock, which the supervisor releases when the listener has exited, before it unregisters and deletes anything. If unregistering fails or the command is interrupted, it clears `removing` and the supervisor starts the runner again. If the command is killed, `removing` stays set, so the runner is not started; the supervisor logs this at its next start, and running `runner remove` again finishes the removal. `runner list` shows such a runner as `Removing`.

Changes are not followed while the supervising process itself is stopping: a runner resumed meanwhile starts the next time, `runner remove --force` waits for the drain, and `buildpane stop --force` cancels the jobs.

### Keeping the machine awake

`LocalDashboardSource` asks `IKeepAwake` on every update, so within seconds of a job starting or ending. Windows gets a power request (`PowerRequestSystemRequired` and `PowerRequestExecutionRequired`), which goes away with the process. macOS and Linux run `caffeinate -i cat` or `systemd-inhibit --what=idle cat`: `cat` ends when its input closes, so a killed daemon leaves nothing behind. Only the idle lock is taken, because the sleep lock would also refuse the Sleep that a user chooses. A missing helper is not an error; a refusal is logged once for each job.

### Ephemeral runners

An ephemeral runner deletes its registration after one job, so every cycle needs a new token. BuildPane requests it from `gh` immediately before registering. If `gh` is missing, signed out or lacks permission, the runner enters `NeedsRegistration` with instructions and is not retried in a loop. Setup warns about this in advance. A manually entered token covers only the first registration.

### Only one supervisor

Whoever supervises, a daemon or a local `watch`, holds an operating system lock on `state/supervisor.lock`, and one lock per runner directory in case two BuildPane homes point at it. Locks vanish with their process. A second lock, `state/supervisor.follows.lock`, says that the supervisor loads added runners and lets go of removed ones. Version 0.2 doesn't take it, so after an update `runner remove` can tell that such a supervisor is still running, and asks for a restart instead of waiting forever.

| Command | Daemon reachable | Nothing running | Lock held, daemon unreachable |
| --- | --- | --- | --- |
| `buildpane`, `watch` | attach | supervise in this process | explain and exit nonzero |
| `start` | report it, exit 0 | start a daemon, wait until it answers | explain and exit nonzero |
| `start --watch` | attach | start a daemon, then attach | explain and exit nonzero |
| `daemon` | exit nonzero | supervise | exit nonzero |

With `start --watch`, closing the terminal never stops a build.

On Linux and macOS a managed `daemon` waits beside an existing daemon and discards its logs. Only a requested shutdown exits successfully; a disconnect or daemon error exits nonzero so the service can take over. Invalid configuration is logged and does not restart repeatedly: Linux excludes exit 78 from restarts, and macOS exits successfully to stop relaunching. Fix the configuration and start the service again. Linux retries every 10 seconds without a start limit when a local `watch` holds supervision, then takes over after it closes; the delay avoids a tight loop for other permanent failures. macOS throttles relaunches.

## Job information

| Source | Provides |
| --- | --- |
| Listener stdout | connected, reconnected, job name, start, end and **result** |
| Listener stderr | connection errors, lost registration |
| Job hooks | repository, workflow, branch, commit, actor, run number |
| `_diag/Worker_*.log` | step names, results and times; result fallback if the listener dies |
| `_diag/pages/*_{job id}_*.log` | step output with `##[error]` and `##[warning]` |

These are the relevant formats. None of them is a documented interface, so unknown lines are ignored and a parser failure never affects the job.

```text
2026-12-23 20:53:48Z: Listening for Jobs
2026-12-23 20:54:02Z: Running job: build
2026-12-23 20:55:10Z: Job build completed with result: Succeeded
[2026-12-23 20:54:05Z INFO StepsRunner] Processing step: DisplayName='Run tests'
[2026-12-23 20:54:09Z INFO StepsRunner] Step result: Failed
```

- Results are `Succeeded`, `SucceededWithIssues`, `Failed`, `Canceled`, `Skipped` and `Abandoned`. The completed hook runs before the result exists and cannot report it.
- Worker log messages can span lines. The multi-line `Job message:` dump is skipped entirely.
- `Step result:` with nothing after it means the step succeeded.
- A skipped step has no `Step result:` line, only `Skipping step due to condition evaluation.` It is `Skipped`, not succeeded.
- If a step's condition cannot be evaluated, there is no `Step result:` line either, only `Update job result with current step result 'Failed'.` The step failed.
- A step whose log ends without any of these lines is `Unknown` and must not be shown as succeeded.
- The runner buffers step output, so it arrives in blocks of a few kilobytes rather than line by line.
- Files are opened with `FileShare.ReadWrite | FileShare.Delete`, because the runner is still writing them and later deletes them.

### Job hooks

The runner reads `ACTIONS_RUNNER_HOOK_JOB_STARTED` and `ACTIONS_RUNNER_HOOK_JOB_COMPLETED` from the `.env` file in its root, which overrides the process environment. BuildPane edits only these two lines. Each runner has its own `.env` file and its own scripts, so several runners do not interfere. Changes apply when the listener starts.

- **Scripts** are `.ps1` on Windows and `.sh` elsewhere. The runner also accepts `.js`, but not `.cmd`. On Windows it uses `pwsh`, or Windows PowerShell when that is missing, without overriding the execution policy. If the policy would block the script, hooks are not installed, because a hook that cannot run fails the job.
- **Events** are written to a temporary file and renamed into the queue, so a reader never sees half an event.
- **Telemetry never fails a job.** The generated code traps every telemetry error and continues to the chained hook; without a chained hook it exits 0.
- **Existing hooks**, from the runner's `.env` or otherwise from the environment that BuildPane runs in, are saved in `state/` and called by the generated script. Their nonzero exit code is preserved, including when a configured hook is missing; failures are reported in the job log. The opt-in top-level `hooks.ignoreChainedHookExitCode` configuration setting defaults to `false`; `true` ignores chained failures, not missing telemetry. Setup and `doctor` report the effective policy.
- Chained `.sh`, `.ps1` and `.js` hooks use the same shell or bundled Node runtime as the runner. If refreshing a runner's generated hooks fails, BuildPane reports it and still starts that runner and the remaining runners with their existing scripts.
- **Refreshing** happens before supervision starts and after `runner update`. It recognizes the exact previous BuildPane templates and only replaces owned scripts; it leaves externally changed scripts and `.env` entries alone and preserves the originals for uninstall.
- **Uninstalling** restores the saved lines, or removes them if there were none. Lines that someone changed in the meantime are left alone.
- Hooks must be uninstalled before their scripts are deleted, because the runner fails every job when a configured script is missing.

## Cleanup

`buildpane clean` removes stale checkout directories and old diagnostic logs. `--dry-run` previews deletion; `--runner` limits it to one configured ID; `--diag-only` leaves work folders untouched. The default age is seven days, measured from both the top-level checkout and its newest entry; `--older-than 0` allows any age. The tool cache (`_tool`), runner bookkeeping (`_actions`, `_temp`, `_PipelineMapping`) and loose work-folder files are preserved. Current runner and worker logs are preserved, and links are removed but never followed.

A daemon-supervised runner can be cleaned once it is fully paused and its runner lock is free. Run `buildpane runner pause <runner>` first and wait until the runner is paused; draining, busy and idle supervised runners are skipped. A paused runner whose lock is held (for example, by an update or removal) is also skipped. Local `watch` and other supervised runners are skipped; stop BuildPane supervision with `buildpane stop` and retry. External runner listeners or workers cause their runner to be skipped; stop those runners before cleaning. Activity is checked again before deletion, but an external runner started in the small window after that check cannot be prevented. Resume is accepted during cleanup, but the listener waits until cleanup finishes. A checkout containing both `config.sh` and `run.sh` is treated as a runner installation and preserved with exit code `1`. Unsafe paths, access errors and locked files are reported without blocking cleanup of other entries. Exit code `1` means a cleanup or access failure; skipped busy, missing or newer entries alone return `0`. `--json` still emits a result for partial failures. `status` and `doctor` report total `_work` size, including the tool cache; `status --json` calls it `workBytes`, and an unmeasured size is shown as unavailable.

`AutoCleanup` does the same for `settings.cleanup.belowGigabytes`, in the supervising process. `RunnerFleet.RunWhileIdleAsync` takes a listening or paused runner out of service with a `RunnerHold`, waits until its lock is free, runs `RunnerCleaner` and puts it back. It asks for the free space again before each removal, stops at 110% of the limit, and leaves that runner alone for an hour afterwards, or for six when nothing could be removed because of errors. A dry run comes first, because stopping a runner can lose a job that GitHub is just handing out: without anything to remove the runner stays in service. A busy runner gets its turn when its job has ended.

`doctor` allows up to 15 seconds for its own low-priority work-folder scan and distinguishes a timeout from missing or unreadable folders. The daemon measures a work folder again every 30 seconds while a job runs in it, once after the job, and otherwise every 30 minutes or when an entry in it, or up to two levels below it, was added or removed. `status` uses a 250 ms fallback when the daemon has no complete cached measurement, so it does not wait for the scan. Checking for queued jobs can take longer; see [Job alerts](#job-alerts).

## Daemon protocol

**Transport.** A named pipe on Windows and a Unix domain socket elsewhere. The pipe name contains a hash of the data directory, so separate homes do not collide.

Unix socket paths are limited to 103 UTF-8 bytes on macOS and 107 on Linux, excluding the terminating NUL. `start`, `daemon` and `doctor` report an overlong path and suggest shortening `BUILDPANE_HOME`; Linux can also use a short absolute `XDG_RUNTIME_DIR` when `BUILDPANE_HOME` is unset.

On Windows, a missing named pipe is briefly checked again; a pipe that exists but cannot accept a client is retried by commands instead of being reported as a stopped daemon.

**Access.** Current user only. The daemon creates the pipe with `PipeOptions.CurrentUserOnly`, and clients check its owner before they send anything, so they never talk to another user's impostor. That option would refuse an elevated terminal of the same user, because it compares the pipe's owner with the owner of new objects, which is then the Administrators group. Clients accept their user or that owner, and let the server identify but not impersonate them. The socket lives in a `0700` directory whose owner and mode are checked before use. A stale socket is deleted only while holding the supervisor lock. The daemon should not run elevated, because normal terminals could then not attach.

**Framing.** A 4-byte little-endian payload length, then one UTF-8 JSON object with a `type` property. The length is checked before any payload is allocated: at most 64 KiB from clients and 4 MiB from the server.

| Type | Direction | Purpose |
| --- | --- | --- |
| `hello` | client → server | protocol and app version; must arrive within 5 seconds |
| `welcome`, `rejected` | server → client | accepted, or refused with a reason |
| `snapshot` | server → client | full state, first right after `welcome`, then on change and at least every 2 seconds |
| `logs` | server → client | batch of entries plus the number dropped |
| `command` | client → server | restart, pause or resume a runner, cancel its job, list or end the job's processes, or shut down |
| `commandResult` | server → client | outcome, matched to its command by `id` |
| `goodbye` | server → client | planned shutdown |

**Versioning.** The protocol version must match exactly. Within a version, properties may be added and unknown ones are ignored. After an update that changes the version, clients are told to restart the daemon.

An unknown enum value cannot be ignored: it makes the whole frame unreadable. `hello` and `welcome` therefore also carry a `revision`, which is raised whenever an enum on the wire gains a value; peers that send none count as 0. A new version must not use such a value with an older peer. Since revision 1 there is `Paused`, which older clients receive as `Stopped`, and pause and resume, which a client refuses to send to an older daemon. Revision 2 adds canceling one job and revision 3 the processes of a job, with the same refusal. The protocol version stays the same, so `buildpane stop` can still stop an older daemon after an update.

**Backpressure.** Each client has its own writer. Only the newest unsent snapshot is kept, and at most 1,000 log entries, dropping the oldest and counting them. A write that takes longer than 5 seconds disconnects the client. Supervision never waits for a client.

**Bad clients.** An oversized, malformed or unexpected frame closes that connection only. The server accepts up to 8 clients and 10 commands per second from each. A client treats 10 seconds without a frame as a lost connection.

### Other machines

`watch` can show the daemons of other machines, listed under `machines` in `config.json`. For each it starts `ssh <host> buildpane relay` or `wsl.exe -d <distribution> --exec sh -lc "exec buildpane relay"` and speaks the daemon protocol over the standard input and output of that process.

**Relay.** `buildpane relay` connects to the daemon of its machine, writes one line `buildpane-relay:{"status":...,"appVersion":...}`, and then copies bytes in both directions without reading them. When either side closes, it ends. Whatever a login script prints before that line is skipped, up to 64 KiB. The daemon sees an ordinary client, so version checks and limits are the usual ones. The relay opens no port and keeps nothing.

**Which daemon.** The environment of an SSH session can lack `XDG_RUNTIME_DIR`, so on Linux the relay also looks in `/run/user/<uid>/buildpane` when `BUILDPANE_HOME` is unset. On Windows, an administrator who signs in over SSH is elevated while the daemon is not, which the connection allows for.

**Never a question.** `ssh` runs with `BatchMode` and `StrictHostKeyChecking=yes`, and without agent, X11 and port forwarding. It never becomes the shared connection of other sessions (`ControlMaster=no`). A host that is unknown or needs a password is an error that says what to do. A WSL distribution that is not running is left alone. Names, hosts and paths are validated so that none can be read as an option or as shell syntax.

**Independent connections.** `MachinesMonitor` runs one loop per machine. A connection attempt may take 25 seconds, and the next one follows after 5 seconds, doubling up to 5 minutes; only a connection that lasted 30 seconds resets this. A snapshot with missing parts ends the connection it came from, and if one still cannot be drawn, the dashboard hides the other machines instead of ending. The snapshot of a machine is dropped when its connection ends, so nothing old looks current. Log lines of these connections are read and thrown away. `watch --machine` shows them, and ends when the connection does.

**Changes.** Runners of other machines get the ID `machine/runner` in the Runners tab; a `/` cannot occur in either part, so equal IDs stay apart. The dashboard sends a command for such an ID over the connection that `MachinesMonitor` keeps, never to its own daemon, and asks first with the name of the machine. `MachineSource` wraps every such connection, also for `watch --machine`. It names the machine in answers, reports a connection that ended before the answer as an unknown outcome instead of a failure, and never passes on a shutdown. With `viewOnly` in the machine's entry it passes on only the request to list a job's processes. That protects from mistakes. It is not a security boundary, because whoever can use `ssh` can also run `buildpane` there.

## Security

**A self-hosted runner executes whatever a workflow tells it to, with your permissions.** On a public repository, anyone who can open a pull request may get that far. BuildPane shows a warning that must be confirmed before registering a runner for a public repository, and cannot detect every such case: without `gh`, a private and a nonexistent repository look the same.

- **Redaction comes first.** `ILogHub` is the only entry point for log text and redacts before buffering, so storage, screens, `--json` output, the daemon log and IPC only ever see redacted text. Errors shown from child processes, and hook fields written to history, use the same redactor. The runner masks known secrets itself; this is a second layer and, being pattern-based, not a guarantee. Values are recognized by the name in front of them, and well-known key formats also without one. `PrivateKeyLines` follows a private key over several lines, because each of them alone looks like any other text.
- **Untrusted text.** Workflows control job names, branch names and output. Control characters and escape sequences are removed, and markup is escaped before rendering.
- **Tokens stay off command lines and disks.** Runner tokens are held as `SecretValue`, passed to the runner through `ACTIONS_RUNNER_INPUT_TOKEN`, and never saved. While registration runs, processes of the same user or an administrator can still read that environment. BuildPane does not store GitHub credentials; `gh` does.
- **Credential files are never opened.** `.credentials` and `.credentials_rsaparams` belong to the runner. Registration is detected by the existence of `.runner`.
- **Jobs do not inherit your tokens.** `GH_TOKEN`, `GITHUB_TOKEN` and `ACTIONS_RUNNER_INPUT_*` are removed from the listener's environment.
- **Other machines are reached as you.** BuildPane stores no credentials for them and opens no port; `ssh` and WSL decide who may connect. Text from them is cleaned like job output.
- **Hook events are untrusted input.** Jobs run as the same user and can write to the queue. Events are limited to 64 KiB, validated, and used only for display and history.

## AI assistants

`buildpane mcp` is a Model Context Protocol server built on `ModelContextProtocol.Core`. One assistant starts it as a child process and talks to it over standard input and output; closing standard input ends it. While it runs, `Console` output goes to standard error, so standard output carries protocol messages only.

- **Same documents.** Read tools return what the matching command prints with `--json`; `JsonOutput` builds both. `get_current_job` returns the active jobs in the shape of `currentJob`, and `get_recent_output` a list of the entries that `watch --json` streams.
- **Another client of the daemon.** Each call that needs live data attaches, reads or sends one command, and detaches. Calls run one at a time, because the daemon accepts few clients. Without a daemon, history, statistics and status still work, and the other tools explain how to start one.
- **Actions are opt-in.** Without `mcp.allowActions` in `config.json` the action tools are not listed. The setting is read again on every action, so turning it off works at once; turning it on takes a reconnect. `cancel_job` needs the id of the job, so an assistant cannot cancel a job that it has not seen. The tools that name a repository accept only those that the Builds tab shows, because the account of `gh` usually reaches more.
- **Redacted and limited.** Every text in a result passes through `ISecretRedactor` again and loses its control characters. A result is at most 48 KiB: long texts are shortened first, then the longest lists lose their oldest entries, and a second text block says what is missing.
- **Untrusted text.** The server instructions and tool descriptions tell the assistant to treat job names, branches and output as data. That is advice to a model, not a barrier.

## Minutes saved

```text
billable minutes         = duration rounded up to a whole minute, per job
Linux-equivalent minutes = billable minutes × multiplier for this operating system
dollars                  = billable minutes × price for this operating system and processor
```

| | Multiplier |
| --- | --- |
| Linux | 1 |
| Windows | 2 |
| macOS | 10 |

GitHub rounds each job up. The multipliers weigh the operating systems relative to Linux and can be changed in `config.json` under `settings.minuteMultipliers`. They are round numbers; GitHub's per-minute prices of $0.006, $0.010 and $0.062 for standard runners give 1.667 and 10.333. Public repositories count as 0 because standard hosted runners are free for them, as do skipped jobs. BuildPane looks up visibility from the job-started hook without delaying history; unknown visibility initially counts as private, and a later result updates that run. The figure is an estimate: a hosted runner would have needed a different amount of time. The estimate is stored with each run, so later multiplier changes do not rewrite history.

Earlier versions used 1.67 for Windows and 10.33 for macOS and saved them in every `config.json`. A file with exactly this pair is read as 2 and 10, and saved that way on the next change; any other values are kept. To use the price ratios, enter 1.667 and 10.333. Runs recorded before the change keep the minutes calculated then, so totals can mix both.

The dollar amount uses [GitHub's prices](https://docs.github.com/en/billing/reference/actions-runner-pricing) for standard runners in private repositories, as of 2026-12-25:

| | x64 | Arm |
| --- | --- | --- |
| Linux | $0.006 | $0.005 |
| Windows | $0.010 | $0.010 |
| macOS | $0.062 | $0.062 |

`settings.minutePrices` changes them (`linux`, `linuxArm`, `windows`, `windowsArm`, `macOS`). A price that is not set stays unset in the file, so it follows the defaults of a later version. The amount is stored with each run and is the price before the usage that a GitHub plan includes. Runs from before prices were recorded keep their minutes and count in `unpricedRuns`; nothing gives them a price later. `dollarsSaved` is `null` when no run that would have been billed has a price. Amounts are added up unrounded.

## History database

`history.db` is a SQLite database whose `PRAGMA user_version` is the schema version. A newer version than the application knows is refused. Upgrades run in one transaction that takes the write lock first, so they apply completely or not at all, and processes that start together do not repeat them.

| Version | Adds |
| --- | --- |
| 1 | runs |
| 2 | failing step, run URL and log excerpt; index on the run ID |
| 3 | steps, in a table of their own |
| 4 | dollars saved |

A job is saved several times as its metadata arrives. The columns of version 2 and the steps keep their value when a later save has none. The excerpt holds at most 40 lines and 16 KiB, is redacted before it is saved, and is read only on request, because lists, summaries and snapshots do not need it.

Steps are saved with the job: number, name, result, start and end. Names are redacted before that. They are read only for `RunHistoryQuery.IncludeSteps`, which the run details in the dashboard and `buildpane history <run-id>` use, and are deleted with their job. The store compares each step with the same step in up to 20 earlier runs of the job that have steps. Steps match by name, and by order among steps of the same name, because their numbers move when a workflow changes. Only successful steps count for the average. A step is marked as slower when it took at least 1.5 times the average and 10 seconds more. Lists in the CLI's JSON leave out `steps`; it remains present for live `currentJob` and `lastJob` values, even when empty.

Non-successful jobs keep the failing step when known, the run URL and an excerpt favoring errors and warnings. `buildpane logs <run-id>` shows all matching jobs; `buildpane logs --last-failed` shows the latest failed job. `JobLogStore` keeps the whole output of the steps in `logs/jobs`, one text file for each job, named after the start and the id of the job. The supervisor writes each line right after masking it, outside its own lock, and closes the file when the next job starts, because output can arrive after the result. A file that passes 32 MB is rewritten with its first and its newest 8 MB. Old files are removed when a job starts and once a day (`settings.jobLogs`). The dashboard and `buildpane logs` read the files themselves, so the daemon protocol does not carry them. `buildpane rerun <run-id>` and the dashboard's `X` action rerun failed jobs with `gh run rerun --failed`; the dashboard asks for confirmation. `gh` must be installed and authenticated. History follows `settings.historyRetentionDays` (default `365`; `0` keeps it forever); older runs are deleted when supervision starts and once a day after that. Only the supervising process writes history, so it reads the totals again only after `IRunHistoryStore.Changes` has risen.

The dashboard is organized into tabs, listed in `DashboardTabs`: **Overview**, **Runners**, **Builds** and **History**. `Tab` and `Shift+Tab` move between them and number keys jump to one. Each tab keeps its own selection and log scroll position, and leaving a tab cancels a pending confirmation. The bar shortens its names on narrow terminals, never wraps, and disappears when there are too few rows. A tab can show the number of things that need attention; on Runners these are runners that are retrying, unregistered or faulted, or that have a job alert, and on Builds the alerts about queued jobs. The Runners tab has its own selection, which its output pane, `R`, `D` and `C` follow; `Enter` focuses that runner on Overview.

`JobLimiter` applies `settings.jobs`, or `jobs` of a runner, to everything below the runner's listener, twice in the first second of a job: once when the worker process exists and once for what that had just started. Later processes inherit it. `ProcessLimiter` uses a priority class and a job object with a CPU rate on Windows, nice values elsewhere, and on Linux with systemd a transient scope with `CPUQuota` and `CPUWeight`, which it creates through `busctl` because `systemd-run` cannot take a process that already runs. That takes the worker out of the control group of the BuildPane service, so the scope is bound to the service: it ends with it after a crash, and a normal stop waits for the job as before.

`UpdateChecker` looks for a newer BuildPane among the releases on GitHub. All processes share `state/buildpane-release.json`, whose time is written before the request, so a failed check is not repeated for a day either. Only the dashboard checks by itself; `settings.checkForUpdates` turns that off, and `buildpane version --check` asks regardless. `UpgradeAdvice` names the upgrade command by the folder that BuildPane runs from.

Panes use the colors of the dark theme, which stand for a meaning such as success or a caution. `Palette` replaces them in the finished output with those of `settings.theme`, so a pane never has to know the theme, and a new color needs an entry there. Text has a contrast of at least 4.5 to 1 with its background, or 7 to 1 in the high contrast theme. Color must never be the only difference between two states. `TerminalBackground` asks the terminal for its background color (`OSC 11`) before the dashboard opens, except for the `dark` and `light` themes. The answer arrives as key presses. A second question that every terminal answers ends the wait, which is half a second at most. An answer that comes later, whole or in pieces, is dropped for 10 seconds so that it cannot act as hotkeys, and keys that the user types meanwhile are kept. Commands that only print, such as `stats`, never ask, because reading the answer would take what the user already typed for the shell. Without an answer, `COLORFGBG` decides, and otherwise the background counts as dark.

The Builds tab shows what GitHub reports, not what BuildPane supervises. `BuildsMonitor` polls in the dashboard's own process, attached or local, so the daemon needs no GitHub access for it and the daemon protocol does not carry it. `GitHubBuildsClient` makes every request with `gh api --include`:

| | |
| --- | --- |
| Repositories | Those of enabled runners and `settings.repositories`; for an organization runner, the ten it built most often according to history |
| Runs | The newest 30 per repository, every 15 seconds while one is active and every minute otherwise. If there are more, older runs that are still active are looked up once a minute |
| Jobs | For the opened run, every 10 seconds until it finishes. For job alerts, once a minute for up to 10 runs that have been active longer than `waitingMinutes` |
| Rate limit | Unchanged answers use ETags and are free. Polling uses at most about a quarter of the hourly limit, so it slows down with many repositories, and pauses until the reset when a tenth is left. A pause that GitHub asks for is respected |
| Failures | Shown per cause. Known runs stay visible, except for a repository the account can no longer read |

A job counts as local when its runner name matches a configured runner that serves the repository, including one that was disabled or removed while the dashboard is open. GitHub offers no live output for other jobs, so those open in the browser while they run. The log of a finished job comes from GitHub through `gh`, for local jobs too, with the same view, cleaning and masking as a full log of this computer; it is kept in memory only while it is shown, and leaving the view ends the download. `GitHubBuildsClient` also starts workflows. GitHub has no endpoint for the inputs of a workflow, so `WorkflowFile` reads them from the file: on the default branch to list what can be started, because GitHub looks there, and on the chosen branch for its inputs. Answers reach the form with a ticket, so one that comes after the user went on is ignored. Inputs go to `gh` over standard input, never on its command line. Addresses are built from the validated repository and numeric IDs, never taken from an answer. `buildpane builds` prints the same list; it exits with 1 when any repository could not be read, and prints the reasons to standard error.

### Job alerts

A `JobAlert` has a kind, a reason and a command to try. Alerts are worked out again on every update, so they clear by themselves, and nothing is canceled. Thresholds are in `settings.alerts`; `0` turns an alert off.

| Alert | Worked out by | From |
| --- | --- | --- |
| Slow, possibly stuck | `JobWatch`, in the process that supervises the runners; part of `DashboardSnapshot.Alerts`, so the daemon sends them to every client | Job history, runner output and `IProcessSampler` |
| Waiting, no matching runner | `QueueWatch`, in the process that shows them, because the daemon has no GitHub access | `BuildsMonitor` and the runner states |

`IProcessSampler` reads the CPU time and memory of all processes every 10 seconds while a job runs: `/proc` on Linux, `NtQuerySystemInformation` on Windows and `proc_pidinfo` on macOS. `JobWatch` adds up what the listener and everything below it used. Below 2% of one core counts as idle. Without a measurement, or after a gap such as sleep, a job counts as busy, so a missing value never raises an alert. Work outside that process tree, such as in a container that the Docker daemon runs, is not seen, and neither are processes of other users on macOS, for example under `sudo`; such a job is only called stuck if no output arrives either. The runner hands over output in blocks of a few kilobytes, so a job that prints very little can look silent for a while.

The usual time of a job is the average of its last 20 successful runs with the same name, so matrix jobs are kept apart. A slow job also has to be at least a minute over it. A queued job matches a runner that serves its repository and has all its labels, including the ones GitHub assigns. Jobs without labels (runner groups only) and jobs with a GitHub-hosted label are skipped, and so are jobs that a concurrency group holds back. `buildpane status` and the `get_status` tool ask GitHub once, for at most 10 seconds, and leave the queue alerts out when `gh` is missing or signed out. When it could not check everything for another reason, `status` says so on standard error and `get_status` in a note.

### Job processes

`JobWatch` also puts the CPU and memory of each busy runner in its `RunnerState`. The process list itself is only read on request: `T` sends `ListProcesses` every 2 seconds to the process that supervises the runners, and the answer is in the command result. It is never in a snapshot, so command lines don't reach `status --json`, logs or AI assistants. `JobProcesses` redacts them, removes control characters and only then shortens them.

The list starts below `Runner.Worker`, the listener's child that runs the job, so the runner's own processes cannot be selected. `EndProcess` names a process by id and start time, and `JobProcesses` looks it up in a fresh tree of the same job before `IProcessControl` ends it and its children. A reused id, another job or a process outside the job is refused.

`H` opens the History tab, with recent runs and repository statistics. Arrow keys select a run; `Enter` opens its details, `Esc` returns, and `X` asks to rerun failed jobs. The log view supports pause, scrolling and filtering; `N` cycles the focused runner, `R` restarts an idle runner, `D` drains/pauses or resumes the focused runner and `C` cancels its job after asking. With several runners, `R`, `D` and `C` require an explicit selection.

### Notifications

Notifications are opt-in: `notifications.onFailure`, `onComplete` and `onAlert` in `config.json`. `buildpane watch --notify` adds all job completions for that dashboard. `JobNotifier` decides what is new, for both of these senders:

| Sender | How | When |
| --- | --- | --- |
| `DesktopNotifier`, in the daemon | `IDesktopNotifications`: a toast through Windows PowerShell, `osascript` on macOS, `notify-send` on Linux | Whenever the daemon runs in a desktop session |
| An open dashboard | The terminal sequence OSC 9 | For everything that the daemon does not send |

The daemon puts the settings it acts on in `DashboardSnapshot.DesktopNotifications`, and attached dashboards leave those jobs to it. While it cannot send, because there is no desktop session, Windows notifications are turned off or a notification failed, that value is empty, so dashboards take over. A notification that failed is named in `UndeliveredNotices`, and a dashboard that had left it to the daemon shows it then. A dashboard from before this feature doesn't know the value and also notifies. It logs the reason once and tries again every five minutes. Alerts about queued jobs come only from a dashboard, because the daemon has no GitHub access for them. When the daemon stops, it still reports the jobs that ended with it.

Titles and details are cleaned, redacted and shortened. They reach the system as arguments or environment variables, never as part of a script. On Windows, toasts need an application ID, so the first one registers `BuildPane` under `HKCU\Software\Classes\AppUserModelId`. The ID is the plain name, because Windows remembers the bare ID as the sender if it once saw a notification without the registration. Terminal notifications are never emitted in plain text, JSON or redirected output.

## Distribution

BuildPane ships as a .NET tool and as self-contained single files for six platforms:

```shell
dotnet publish src/BuildPane.Cli -c Release -r <rid> --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

They are neither trimmed nor compiled ahead of time, because `Spectre.Console.Cli` finds commands and settings through reflection. `BuildPane.Core` stays AOT-compatible, with source-generated JSON and AOT analyzers enabled.
