# Security policy

## Reporting a vulnerability

Use [GitHub private vulnerability reporting for swigerb/BuildPane](https://github.com/swigerb/BuildPane/security/advisories/new). Include the affected version, operating system, reproduction steps and impact when available. Do not post exploit details or secrets in a public issue.

## Self-hosted runners

Use self-hosted runners only with private repositories you trust. Workflows execute with the permissions of the account running the listener. On a public repository, someone who can open a pull request may be able to execute workflow code on your machine. BuildPane's registration design warns when it detects a public target and requires confirmation; without an authenticated GitHub CLI (`gh`), it cannot distinguish a private repository from a nonexistent one. Do not use a privileged account for the runner.

## Local data and credentials

BuildPane's storage design includes `config.json`, SQLite run history and duration estimates, downloaded runner archives, hook events, state (including locks, saved hook settings and listener process IDs), and redacted daemon logs. Runner installations and generated hook scripts are stored separately. `BUILDPANE_HOME` moves these locations under one directory; otherwise the application uses platform-appropriate paths.

BuildPane does not store GitHub credentials or registration tokens. It passes registration tokens through `ACTIONS_RUNNER_INPUT_TOKEN`, not command-line arguments or files; processes running as the same user or an administrator can still inspect that environment while registration runs. The listener does not inherit `GH_TOKEN`, `GITHUB_TOKEN` or `ACTIONS_RUNNER_INPUT_*`. The GitHub CLI manages its own credentials. BuildPane never opens the runner's `.credentials` or `.credentials_rsaparams`; it checks for `.runner` to detect registration.

The redaction design masks known secrets registered through `::add-mask::`, GitHub personal access token prefixes, Bearer tokens and common key/token patterns before buffering, displaying, storing or sending log text. The runner also masks known secrets. Redaction is best effort, not a guarantee: do not print secrets, and treat hook events and workflow-controlled text as untrusted.

## Runner downloads

The download design verifies the official `actions/runner` archive against its release asset's SHA-256 digest or, if absent, the matching `BEGIN SHA <rid>` marker in the release notes. A missing digest or mismatch stops installation. Cached archives are hashed again before use, and extraction rejects absolute paths, traversal and links that escape the installation directory.
