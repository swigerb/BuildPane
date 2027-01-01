# Security policy

## Reporting a vulnerability

Use [GitHub private vulnerability reporting for swigerb/BuildPane](https://github.com/swigerb/BuildPane/security/advisories/new). Include the affected version, operating system, reproduction steps and impact when available. Do not post exploit details or secrets in a public issue.

## Self-hosted runners

Use self-hosted runners only with private repositories you trust. Workflows execute with the permissions of the account running the listener. On a public repository, someone who can open a pull request may be able to execute workflow code on your machine. BuildPane warns when it detects a public target and requires confirmation; without an authenticated GitHub CLI (`gh`), it cannot distinguish a private repository from a nonexistent one. Do not use a privileged account for the runner.

## Local data and credentials

BuildPane stores `config.json`, SQLite run history and duration estimates, downloaded runner archives, hook events, state (including locks, saved hook settings and listener process IDs), redacted daemon logs, and the full redacted output of recent jobs. Runner installations and generated hook scripts are stored separately. `BUILDPANE_HOME` moves these locations under one directory; otherwise the application uses platform-appropriate paths.

BuildPane does not store GitHub credentials or registration tokens. It passes registration tokens through `ACTIONS_RUNNER_INPUT_TOKEN`, not command-line arguments or files; processes running as the same user or an administrator can still inspect that environment while registration runs. The listener does not inherit `GH_TOKEN`, `GITHUB_TOKEN` or `ACTIONS_RUNNER_INPUT_*`. The GitHub CLI manages its own credentials. BuildPane never opens the runner's `.credentials` or `.credentials_rsaparams`; it checks for `.runner` to detect registration.

BuildPane masks known secrets registered through `::add-mask::`, GitHub personal access token prefixes, Bearer tokens and common key/token patterns before buffering, displaying, storing or sending log text. The runner also masks known secrets. Redaction is best effort, not a guarantee: do not print secrets, and treat hook events and workflow-controlled text as untrusted.

Failed-run details and log excerpts are redacted before being written to SQLite. Excerpts are bounded to 40 lines and 16 KiB and follow history retention (365 days by default; `0` keeps history forever). `buildpane logs` and the dashboard history can display them, so treat local history as sensitive.

The whole output of every job that ran on this computer is kept in `logs/jobs`, redacted in the same way and readable only by your account: up to 500 MB and 30 days by default. `"jobLogs": { "megabytes": 0 }` under `settings` in `config.json` keeps none and removes the existing logs when the next job starts, or within a day. A value that a workflow masks later stays readable in the lines before that. Treat these logs as sensitive.

Once a day, an open dashboard asks GitHub for the list of BuildPane releases, without saying who asks; `"checkForUpdates": false` under `settings` turns that off. Rerunning failed jobs uses the authenticated GitHub CLI; no credential is saved by BuildPane.

BuildPane's job-hook telemetry is fail-open, but pre-existing hooks chained by BuildPane retain their exit codes and can block jobs by default. A missing configured hook also fails. Only opt out of chained hook failures when that is acceptable for your machine or repository policy: set `"hooks": { "ignoreChainedHookExitCode": true }` in `config.json`. The default is `false`; changes apply when supervision starts or `buildpane runner update <runner>` runs.

## AI assistants

`buildpane mcp` serves the program that starts it over standard input and output and opens no network port. It returns runner configuration, history and output to that assistant, redacted with the same best-effort patterns and limited in size; the assistant normally sends them to its provider. Job names, branches and output are written by workflows and can contain instructions aimed at an assistant. The tool descriptions label them as untrusted data, which lowers the risk but cannot remove it. The tools that change something stay off until you set `"mcp": { "allowActions": true }` in `config.json`; keep your assistant's confirmation prompts on when you do.

## Runner downloads

BuildPane verifies the official `actions/runner` archive against its release asset's SHA-256 digest or, if absent, the matching `BEGIN SHA <rid>` marker in the release notes. A missing digest or mismatch stops installation. Cached archives are hashed again before use, and extraction rejects absolute paths, traversal and links that escape the installation directory.
