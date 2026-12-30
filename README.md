# BuildPane

![BuildPane logo](https://raw.githubusercontent.com/swigerb/BuildPane/main/site/assets/apple-touch-icon.png)

**All the build panes. None of the build pain.**

*Take the pain out of local GitHub builds—one pane at a time.*

[Project website](https://swigerb.github.io/BuildPane/)

![BuildPane dashboard with a running job and live output](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-running.svg)

BuildPane manages GitHub's official `actions/runner` on Windows, macOS and Linux. It gives local runners a live terminal dashboard with job steps, host metrics and redacted output.

## Quickstart

Download the self-contained binary for your operating system and architecture from [GitHub Releases](https://github.com/swigerb/BuildPane/releases). No .NET installation is needed. Extract it and put `buildpane` (`buildpane.exe` on Windows) on your `PATH`. To verify the download, compare its SHA-256 checksum with `SHA256SUMS` from the same release. From version 0.3, `gh attestation verify <file> --repo swigerb/BuildPane` also proves that the file was built from this repository by its release workflow.

The binaries aren't [code-signed](https://github.com/swigerb/BuildPane/blob/main/docs/signing.md) yet. After verifying the checksum, on macOS you can clear the browser's quarantine flag with `xattr -d com.apple.quarantine buildpane`; on Windows, SmartScreen may warn—choose **More info**, then **Run anyway**.

```sh
buildpane init
buildpane watch
```

Or, if you have the .NET 11 SDK, install the global tool from NuGet.org:

```sh
dotnet tool install -g BuildPane
buildpane init
buildpane watch
```

To build from source, see [Contributing](https://github.com/swigerb/BuildPane/blob/main/CONTRIBUTING.md). Self-contained downloads and the starter Winget and Homebrew packaging are described in the [packaging guide](https://github.com/swigerb/BuildPane/blob/main/docs/packaging.md). Winget and Homebrew installs are not available until the owner submits the manifests and publishes a tap.

Run `buildpane --help` to see the available commands. The GitHub CLI (`gh`) is optional; setup also supports manual registration tokens. If GitHub's anonymous API rate limit is reached while looking up the runner release, wait and retry, or sign in with `gh auth login` to use authenticated lookup. `buildpane init --help` lists options such as `--repo`, `--ephemeral` and `--token-stdin`.

## Dashboard tabs

Next to the overview above and [History](#history-and-stats), the dashboard has a tab for each of these. The pictures use made-up data.

**Runners** lists every runner with its state, job, CPU and memory:

![Runners tab with the runners of this computer and of two other machines](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-runners.svg)

**Builds** shows the runs of your repositories on GitHub, on any runner. Open one for its jobs and steps, rerun failed jobs or cancel it:

![Builds tab with running, queued, failed and finished builds](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-builds.svg)

**Machines** shows your [other machines](#several-machines-in-one-view), reached through WSL or SSH:

![Machines tab with this computer, two connected machines and an unreachable one](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-machines.svg)

## Commands

| Command | What it does | `--json` |
| --- | --- | --- |
| `buildpane` / `buildpane watch` | Open the dashboard; attach to a daemon if one is running | Yes (`watch`; the default command also accepts it) |
| `buildpane watch --machine <name>` | Show another machine; see [Several machines in one view](#several-machines-in-one-view) | Yes |
| `buildpane init` | Set up a runner interactively | No |
| `buildpane runner discover` | Find repositories whose workflows use self-hosted runners, and add runners for them | Yes |
| `buildpane runner add`, `buildpane runner remove <runner>`, `buildpane runner update <runner>` | Register, remove or update a runner by configured ID | Yes |
| `buildpane runner import <folder>` | Take over a runner that is already installed and registered | No |
| `buildpane runner pause <runner>`, `buildpane runner resume <runner>` | Drain and pause one runner, or resume it; `--all` instead of a runner does it for every one and asks first, or pass `--yes` | Yes |
| `buildpane runner cancel <runner>` | Cancel the job a runner is working on and keep the runner in service; asks first, or pass `--yes` | Yes |
| `buildpane runner list` | List configured runners | Yes |
| `buildpane start` | Start the daemon; `--watch` opens the dashboard | Yes |
| `buildpane stop` | Drain jobs and stop the daemon; `--force` cancels jobs | No |
| `buildpane daemon` | Supervise runners in the background | Yes (streams log entries) |
| `buildpane status` | Show runners, daemon status, active jobs, job alerts and disk health | Yes |
| `buildpane clean` | Reclaim stale runner work folders and diagnostic logs | Yes |
| `buildpane workflow list`, `workflow run <workflow>` | List the workflows of a repository that can be started by hand, or start one; `--branch`, `--input name=value` and `--yes` answer its questions | Yes |
| `buildpane builds` | List recent GitHub Actions runs on any runner; `--active` shows only unfinished ones, `--repository` another repository | Yes |
| `buildpane history`, `buildpane stats` | Show the latest 50 runs or statistics for all matching history; use `--limit` to change how many | Yes |
| `buildpane logs <run-id>`, `buildpane logs --last-failed` | Show failed steps and redacted log excerpts focused on the failure; a run ID shows all matching jobs. `--full` prints the [whole log](#full-job-logs), `--search <text>` the lines that contain a text | Yes |
| `buildpane rerun <run-id>` | Rerun failed jobs through `gh` | Yes |
| `buildpane mcp` | Serve AI assistants through the Model Context Protocol; see [AI assistants](#ai-assistants) | No |
| `buildpane startup enable`, `buildpane startup disable` | Configure startup with the operating system | No |
| `buildpane startup status` | Inspect startup registration and health | Yes |
| `buildpane version` | Show the version; `--check` asks GitHub whether there is a [newer one](#new-versions) | Yes |
| `buildpane doctor` | Check the runner, hooks, GitHub access, disk and startup | Yes |

Use `buildpane watch --no-tui` for plain-text output when you don't want the dashboard, for example with a screen reader. Redirected output also uses plain text automatically. `--json` writes clean JSON to stdout; errors and other messages go to stderr as JSON, one object per line. `--no-input` makes any command fail instead of asking. [Command line for scripts](https://github.com/swigerb/BuildPane/blob/main/docs/cli.md) lists exit codes, error codes and what each command changes, and `buildpane --skill` prints a guide for AI agents.

`buildpane history <run-id>` shows the steps of a run's jobs next to their average in up to 20 earlier runs of the same job, and marks the ones that took much longer: at least half as long again, and 10 seconds more. With `--json`, a job without `steps` ran before BuildPane recorded them. The lists in `history --json`, `logs --json` and `status --json`'s `snapshot.recentRuns` leave out `steps`. `status --json` still includes `currentJob.steps` when a job is active and `lastJob.steps` when a completed job is available, even if either list is empty.

BuildPane can notify you about jobs. All of it is off initially; turn it on under `notifications` in `config.json`, without a restart of the daemon:

```json
{ "notifications": { "onFailure": true, "onComplete": false, "onAlert": true, "onLowDisk": true } }
```

`onFailure` is for jobs that failed or ended without a clear result, for example because the runner crashed, `onComplete` for every finished job, `onAlert` for the [job alerts](#job-alerts) below, and `onLowDisk` when less than `settings.lowDiskThresholdGigabytes` (10) is free on a disk with a work folder. That one comes again only after the space was fine for half an hour. The daemon sends desktop notifications on Windows, macOS and Linux (with `notify-send`), so no dashboard has to be open. Without a daemon, or when it cannot show them, for example because Windows notifications are turned off, an open dashboard sends terminal notifications instead. `buildpane watch --notify` turns those on for all finished jobs. They are never emitted in plain text, JSON or redirected output. `buildpane doctor` says whether desktop notifications can work, and `buildpane doctor --test-notification` sends one.

`buildpane init` and `buildpane runner add` print a ready-to-copy workflow `runs-on` snippet with default and custom labels and the runner group when configured.

A running daemon or dashboard picks up runners that you add or remove within a few seconds, without a restart. Setting `enabled` to `false` on a runner in `config.json` stops it after its job and hides it without unregistering it; `true` brings it back. If `config.json` cannot be read, BuildPane reports it and keeps the current runners.

The dashboard has five tabs: **Overview**, **Runners**, **Builds**, **History** and **Machines**. `Tab` and `Shift+Tab` move between them, and `1` to `5` jump to one. **Runners** lists every runner: `↑`/`↓` and `PgUp`/`PgDn` select one, the output, `R`, `D` and `C` follow the selection, and `Enter` shows it on Overview. A yellow `!` and a number mark a tab with runners or jobs that need attention. Each tab keeps its selection and scroll position.

**Builds** lists recent, queued and running GitHub Actions runs for the repositories of your runners, including jobs on GitHub-hosted runners. `Enter` opens a run with its jobs, steps and runners; on a job, `Enter` shows its log, whichever runner ran it. The log of a failed job opens at the first error; `E` goes to the next one, `/` searches, and `O` opens the job in the browser. For a running job, `Enter` shows the live output when a local runner has it, and otherwise opens the browser, because GitHub has the log only after the job. GitHub deletes logs after a while, 90 days unless the repository says otherwise. In the lists, `O` opens the run in the browser, `X` reruns failed jobs and `C` cancels the run; both ask first. `W` starts a workflow by hand: choose it, fill in the branch and its inputs, and confirm. It offers the workflows that have a `workflow_dispatch` trigger, and needs write access to the repository. `buildpane workflow list` and `buildpane workflow run <file> --input name=value` do the same from the command line. To add repositories, list them in `config.json`, as `owner/repo` or `host/owner/repo`:

```json
{ "settings": { "repositories": ["octo/website"] } }
```

This needs a signed-in [`gh`](https://cli.github.com). For an organization runner, the ten repositories it built most often are shown.

### Job alerts

BuildPane points out jobs that may need you, in the header, the runner lists, `buildpane status`, `status --json` and to AI assistants, with the reason and a command to try. It never cancels anything, and an alert goes away when its reason does:

| Alert | When | Setting under `settings.alerts` |
| --- | --- | --- |
| Slow | A job runs longer than 2 times its usual duration, the average of its last 20 successful runs | `slowMultiplier` |
| Possibly stuck | No new output arrived from a job and its processes used almost no CPU for 15 minutes | `stuckMinutes` |
| Waiting | A job has been queued for 10 minutes although a listening runner here could take it | `waitingMinutes` |
| No matching runner | A job has been queued for 10 minutes and no runner here has its labels | `waitingMinutes` |

`0` turns an alert off, and a changed setting applies without a restart. The runner passes on output in blocks, so a job that prints very little can look silent; raise `stuckMinutes` if that happens. The last two need a signed-in `gh`. Jobs for GitHub-hosted runners, such as `ubuntu-latest`, are left out; a larger hosted runner with a name of your own cannot be told apart from a self-hosted one.

### Sleep

While a job runs, BuildPane keeps the computer from going to sleep by itself. The screen can still turn off, and closing the lid or choosing Sleep works as always. `"keepAwake": false` under `settings` turns this off without a restart.

Windows ends such requests about 5 minutes after the sleep timeout on laptops with Modern Standby that run on battery. On Linux this needs systemd, and a desktop with its own sleep timer may not follow it.

### Lower priority and processor limit

Jobs can use the whole computer. To keep it usable for other work meanwhile, set `jobs` under `settings`, or on one runner under `runners`, whose values then come first:

```json
{ "settings": { "jobs": { "priority": "low", "cpuPercent": 50 } } }
```

`priority` is `normal`, `low`, where other programs come first, or `lowest`. `cpuPercent` is the share of all processors together that a job may use at most. A change applies to the next job. Every program that a job starts follows both, but not containers, WSL or services, which run elsewhere. The part of the runner that talks to GitHub keeps its normal priority.

A limit needs Windows, or Linux with systemd; there, `low` also counts against programs of other sessions. macOS can only lower the priority. When a limit could not be applied, the output of the job says so. `buildpane doctor` tells beforehand when the system has none.

### Quiet hours and battery

Runners can leave the computer alone at certain times, or while it runs on battery. Both are off until you set them under `settings` in `config.json`, and a change applies within a second:

```json
{
  "settings": {
    "quietHours": [
      { "days": ["monday", "tuesday", "wednesday", "thursday", "friday"], "from": "09:00", "to": "17:00" },
      { "from": "23:00", "to": "06:00" }
    ],
    "battery": { "pauseBelowPercent": 50 }
  }
}
```

Times are local. Without `days` they apply every day, and `days` are the days on which they begin, so Friday from 23:00 to 06:00 ends on Saturday. `"battery": { "pause": true }` takes no jobs on battery at all, and `pauseBelowPercent` only when less than that is left. A computer without a battery ignores both.

A running job always finishes. After that the runner is `Paused`, and the dashboard, `buildpane status` and AI assistants say why and until when. It comes back by itself, unless you paused it. `buildpane runner resume` does not override a rule; change the setting instead.

### Automatic cleanup

BuildPane can run the [cleanup](#dashboard-keys) by itself when a disk fills up. It is off until you set a limit:

```json
{ "settings": { "cleanup": { "belowGigabytes": 20, "olderThanDays": 1 } } }
```

When less than 20 GB is free, runners on that disk are cleaned one after another, with the same checks as `buildpane clean`, until about 10% more than the limit is free. Checkouts that were used within `olderThanDays` stay. An idle runner takes no jobs for that moment, and a runner with a job is left alone. The log lists what was removed, and the dashboard and `buildpane status` show how much was freed. If space is still low afterwards, BuildPane tries again after an hour.

### Full job logs

BuildPane keeps the whole output of the jobs that ran on this computer, so you can read it after GitHub has deleted it, or without a connection. On the History tab, open a run and press `L`. `/` searches, `n` and `N` go to the next and previous match, and `←`/`→` show the rest of long lines. `buildpane logs <run-id> --full` prints it, and `--search <text>` finds lines in it.

```json
{ "settings": { "jobLogs": { "megabytes": 500, "days": 30 } } }
```

These are the defaults. When all logs together need more than `megabytes`, the oldest go first; `0` keeps none. `days` never outlasts the history of the job, and `0` keeps logs as long as the history. Changes and removals apply when the next job starts, or within a day. A log of more than 32 MB loses its middle. Secrets that BuildPane knows are masked before the log is written, and the files in `logs/jobs` are readable only by you. As on GitHub, a value that a workflow masks later stays readable in the lines before that.

### Paused runners that become too old

GitHub gives jobs to a runner version only until 63 days after a newer version came out. A runner that listens updates itself, but a paused or stopped one doesn't. From a week before that date, the dashboard, `buildpane status` and `buildpane doctor` name the runner, the date and the command to run: `buildpane runner update <runner>`. BuildPane asks GitHub for the date once a day with `gh`, and shows nothing when GitHub gives none.

### Dashboard keys

In the dashboard, `Q` quits (or detaches), `P` pauses log scrolling, `F` filters to warnings and errors, `N` cycles all runners and individual runners, `R` restarts an idle runner, `D` drains/pauses or resumes the focused runner, `A` pauses or resumes all of them after asking, `C` cancels the focused runner's job after asking, and `?` shows help. With multiple runners, select one with `N` before `R`, `D` or `C`. On Overview, while logs are paused, `↑`/`↓` scroll one line, `PgUp`/`PgDn` scroll one page, and `End` resumes at the live tail. The paused indicator shows lines back / matching lines. `H` opens the History tab; use `↑`/`↓` to select a run, `Enter` for details, `L` for the full log, `Esc` to return, and `X` to confirm rerunning failed jobs.

Canceling one job stops it the way a runner shutdown does, because GitHub can only cancel whole runs. GitHub may show the job as failed, and its `if: always()` steps may not run. To cancel a whole run cleanly, use `C` on the Builds tab or cancel it on GitHub.

`T` on Overview or Runners lists the processes of the focused runner's job, with CPU, memory, running time and command line. Select one with `↑`/`↓`; `K` ends it and everything it started after asking, for example when a build tool hangs. The step that ran it usually fails, and the job goes on as its workflow says. The runner's own processes are not in the list. Known secrets are removed from command lines. Processes that a container or a service runs for the job are not part of it, and Windows and macOS hide the command lines of processes that belong to other users.

The Machines tab lists this computer and [your other machines](#several-machines-in-one-view). `Enter` shows the runners of the selected one.

The Runners tab shows the CPU and memory that each busy runner and its job use, and `status --json` has them as `cpuPercent` (of all cores) and `memoryBytes`. Command lines are never in the JSON.

The active job shows known steps, elapsed time and a historical average when available. Run numbers link to GitHub in supported terminals; the fleet shows each runner's current job or idle state. `[runner update]` appears when a newer GitHub Actions runner release is known; the background check is cached for a day and never blocks startup.

`buildpane clean --dry-run` previews deletion. The default `--older-than 7` requires work and its newest entry to be at least seven days old; `--older-than 0` allows any age. Use `--runner <id>` for one runner or `--diag-only` to leave work folders untouched. The tool cache, runner bookkeeping and current logs are preserved. A daemon-supervised runner can be cleaned once fully paused and its runner lock is free: run `buildpane runner pause <runner>` first. Draining, busy and idle supervised runners, local `watch`, external listeners or workers, and paused runners whose lock is held are skipped; use `buildpane stop` to stop supervision and stop external runners before retrying. Cleanup or access failures return `1`. `status` and `doctor` report total `_work` size, including the tool cache.

`doctor` allows up to 15 seconds to measure `_work` and warns if the measurement times out or the folders are missing or unreadable. `status` keeps its fallback scan short.

If `buildpane runner remove <runner>` cannot delete the installation folder, close anything using it and retry. A runner that BuildPane is supervising finishes its job first; `--force` cancels the job. Use `--local-only` to remove local configuration without unregistering from GitHub.

### Colors

The dashboard and the charts of `buildpane stats` follow `settings.theme` in `config.json`:

```json
{ "settings": { "theme": "light" } }
```

| Theme | Use |
| --- | --- |
| `auto` | The default: `light` when the terminal says that its background is light, otherwise `dark`. `stats` only knows this when the terminal sets `COLORFGBG` |
| `dark`, `light` | For a dark or a light background, whatever the terminal says |
| `high-contrast` | Stronger colors, for the background that the terminal reports |
| `colorblind` | Blue for success and orange for failure instead of green and red, for the background that the terminal reports |

Every status also has a sign or a word, so nothing depends on color. Set the environment variable `NO_COLOR` to turn colors off. A changed theme applies the next time you open the dashboard.

### New versions

After an upgrade, run `buildpane stop` and `buildpane start` before you change any settings, and close open dashboards. A daemon that still runs the old version ignores new settings, and removes them when it saves `config.json`. The first command of the new version may upgrade the history database, which older versions then cannot read.

An open dashboard asks GitHub at most once a day whether there is a newer BuildPane. It then says so for a few seconds with the way to upgrade, which depends on how you installed it, and a wide terminal keeps the new version in the first line. Prereleases are only mentioned if you use one. The request names neither you nor your version, and nothing happens without a connection. `buildpane version --check` asks at once. To turn the daily check off:

```json
{ "settings": { "checkForUpdates": false } }
```

### Several runners at once

On a personal account a runner serves one repository. Repeat `--repo` to add a runner for each one, and use `--count` for several runners per repository, which then run that many jobs at the same time:

```sh
buildpane runner add --repo you/api --repo you/web
buildpane runner add --repo you/api --count 3
```

Several runners get numbered names such as `api-1`. Numbers that are taken are skipped, so repeating the command adds more. If one runner cannot be added, the others are kept, the error says why, and the command returns `1`. Each public repository shows the security warning and needs its own confirmation, or `--allow-public` for all of them.

`buildpane runner discover` lists your repositories whose workflows ask for a self-hosted runner, with the labels they use and the runners here that serve them. In a terminal, you can then pick repositories and add a runner for each. It needs a signed-in `gh`, and checks the workflow files on the default branch of 200 repositories, your own first and then those with the newest pushes; `--limit` checks more. `Possible` means that an expression or a runner group decides. Reusable workflows from other repositories are not followed.

### Several machines in one view

The Machines tab shows the runners of your other machines, such as a WSL distribution or a build server that you reach with SSH. List them in `config.json` on the computer you look from:

```json
{
  "machines": [
    { "name": "linux", "wsl": "Ubuntu" },
    { "name": "build-vm", "ssh": "me@build-vm" },
    { "name": "mac", "ssh": "mac-mini", "command": "/Users/me/.dotnet/tools/buildpane" }
  ]
}
```

`wsl` is the name of a distribution on this computer, and `ssh` a host, `user@host` or a name from `~/.ssh/config`. `command` is needed only when `buildpane` is not on the `PATH` there. If the message says that .NET was not found, install .NET for all users there or set `DOTNET_ROOT` for SSH sessions. The other machine needs BuildPane with a running daemon (`buildpane start`); no port has to be opened for it.

BuildPane never asks for a password. Set up a key for SSH and connect once with `ssh <host>`, so that the host is known. It also doesn't start a WSL distribution that isn't running.

Machines that answer add their runners to the Runners tab as `linux/api-1`. A machine that doesn't is shown with the reason and tried again after 5 seconds, then less and less often up to every 5 minutes; `Enter` on the Machines tab tries at once. For the whole dashboard of one machine with live output, run `buildpane watch --machine linux`, which also works with `--no-tui` and `--json`.

`R`, `D` and `C` also work on the runners of other machines: select one in the Runners tab, or press the key on the Machines tab. They restart it, pause or resume it, or cancel its job, after a question that names the machine. If the connection is lost before the answer arrives, BuildPane says that it does not know whether the change was made. A daemon that is too old for a change says so. To only look at a machine, add `"viewOnly": true` to its entry. That prevents mistakes, but whoever can sign in there can still run `buildpane` there.

The Builds tab, the notifications and the totals are those of this computer. Changes to `machines` apply the next time you open the dashboard.

### Take over an existing runner

`buildpane runner import <folder>` adds a runner that you already installed and registered, without registering it again. BuildPane reads its name, repository or organization, runner group and work directory from the runner's settings, and its custom labels from GitHub through `gh`. It asks for what it cannot read; without a terminal, the error names the options to pass, such as `--labels`.

Stop the runner first. If it is installed as a service, the error shows the commands that remove the service; the registration is kept. BuildPane never opens the runner's credential files. Your job hooks keep running, and a running daemon or dashboard starts the runner without a restart. The folder's path must not contain spaces.

`buildpane runner remove` unregisters an imported runner like any other, but leaves its folder in place. Use `--local-only` to keep the registration as well.

## AI assistants

`buildpane mcp` lets an AI assistant look at your runners through the [Model Context Protocol](https://modelcontextprotocol.io). The assistant starts it and talks to it over standard input and output; it opens no network port. Add it to Claude Code or GitHub Copilot CLI:

```sh
claude mcp add --scope user buildpane -- buildpane mcp
copilot mcp add buildpane -- buildpane mcp
```

The assistant can then list runners and read their status, job alerts, current jobs with steps, recent output, run history, failure details, the [full logs](#full-job-logs) of finished jobs, and statistics. It can also list the workflow runs of the Builds tab, through `gh`. Current jobs and live output need the daemon, so run `buildpane start` first.

Tools that change something are off. To let the assistant pause, resume and restart runners, rerun failed jobs, cancel jobs and cancel whole workflow runs, set `"mcp": { "allowActions": true }` in `config.json` and reconnect. They are marked as changing state, so that the assistant can ask you first, and reach only runs of the repositories that BuildPane shows. Results are redacted and limited in size, but they are sent to your assistant's provider, and job output is untrusted text that can try to mislead an assistant.

## Start with your operating system

On Windows, `buildpane startup enable --mode interactive` opens a terminal at login; `buildpane startup enable --mode background` runs headlessly. macOS (`launchd`) and Linux (`systemd --user`) support only `buildpane startup enable --mode background`. Use `buildpane startup status` to check registration and `buildpane startup disable` to remove it. Startup saves the current `PATH` and `DOTNET_ROOT` for your jobs; after changing them, run `buildpane stop`, then `startup enable` again. On Windows, also run `buildpane start`. If something cuts off the startup task on Windows, it tries again every minute for five minutes after you sign in; run `startup enable` once more if you enabled startup with version 0.2.0 or earlier. On macOS, if `enable` detects changed settings while the daemon is running, it leaves them unapplied and asks you to stop and enable again; it never interrupts a job to reload them.

On macOS and Linux, the background service restarts after an unsuccessful exit, not after a clean `buildpane stop`. If a daemon is already running, enabling startup keeps the service active alongside it; if that daemon disconnects unexpectedly or ends with an error, the service restarts supervision. Invalid configuration is logged and does not restart repeatedly; fix `config.json` and start the service again.

On Linux, if a local `watch` holds supervision when the service starts, it retries every 10 seconds until it can take over after the watch closes. `startup status` and `stop` explain this wait; `stop` does not stop the watch.

On macOS and Linux, Unix daemon sockets have short path limits. If `start`, `daemon` or `doctor` reports that the path is too long, set `BUILDPANE_HOME` to a shorter path. On Linux, when `BUILDPANE_HOME` is unset, you can also set `XDG_RUNTIME_DIR` to a short absolute directory.

In background mode, use `buildpane watch` to attach; closing that terminal does not stop builds. On Linux, if you need startup without a login session, use `loginctl enable-linger`.

## Architecture

BuildPane supervises GitHub's unmodified runner and combines listener output, worker diagnostics and job hooks into the dashboard. The runner and platform services are separate; a local daemon can own supervision while dashboards attach and detach. Run history and duration estimates are stored locally in SQLite. See [Architecture](https://github.com/swigerb/BuildPane/blob/main/docs/architecture.md) for details.

## Security

Use self-hosted runners only with private repositories you trust. Workflows execute with your account's permissions; public repositories can let pull-request contributors run code on your machine. See [Security](https://github.com/swigerb/BuildPane/blob/main/SECURITY.md) for warnings, credentials and redaction limits.

Existing job hooks still run and their nonzero exit codes block jobs by default. BuildPane's own telemetry failures never block jobs. To ignore failures from chained hooks, set `"hooks": { "ignoreChainedHookExitCode": true }` in `config.json` (default: `false`). Changes apply when supervision starts or you run `buildpane runner update <runner>`.

## History and stats

Press `H` in the dashboard to open the History tab, with recent runs and repository statistics. The header shows wall-clock runtime and estimated minutes and US dollars saved. `buildpane stats` separates runtime, rounded billable minutes and Linux-equivalent minutes saved overall and per repository; `--json` preserves those fields and includes the configured multipliers (`minuteMultipliers` is `null` when configuration cannot be read). Statistics remain available when configuration is invalid. The defaults are Linux 1x, Windows 2x and macOS 10x, configurable under `settings.minuteMultipliers`. Dollars use GitHub's prices for standard runners as of 2026-12-25; change them under `settings.minutePrices` with `linux`, `linuxArm`, `windows`, `windowsArm` and `macOS`, in dollars per minute, and restart the daemon. Each run keeps the amount calculated when it ran, and older runs without one are counted separately. These are estimates before the usage your plan includes; GitHub's published prices give slightly different ratios, and public or skipped jobs count as zero. Visibility is refreshed after five minutes; if a lookup fails, BuildPane retries it and keeps unknown visibility counted as private unless a later lookup confirms it is public.

`buildpane stats` also lists jobs that got slower and jobs that are flaky, and the History tab shows the worst of each. A job got slower when the typical time of its last 5 successful runs is at least a quarter and 30 seconds above that of up to 20 runs before them, and more than its usual ups and downs. A job is flaky when it both failed and succeeded on the same commit within 30 days, in a rerun or in separate runs. Jobs with fewer than 10 successful runs, or 5 runs for flakiness, are left out. Workflows started by `pull_request_target` or `workflow_run` always run on the commit of the default branch, so theirs can look flaky when the pull requests differ. Only jobs of your own runners count, because BuildPane has no history of the others. With `--json` they are `slowerJobs` and `flakyJobs`.

![BuildPane history and statistics view](https://raw.githubusercontent.com/swigerb/BuildPane/main/docs/images/dashboard-history.svg)
