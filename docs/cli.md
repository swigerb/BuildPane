# Command line for scripts

Every command works without a terminal. `buildpane --skill` prints a short guide for AI agents, which comes with the program and so always matches the installed version.

## Questions

With `--no-input`, a command never asks. Where it would have to, it fails with the code `input_required` and names the option that supplies the answer, such as `--allow-public` or `--yes`. It never confirms anything by itself. Questions that have a default, such as extra labels, take the default. `buildpane watch --no-input` prints plain text instead of opening the dashboard. Redirected input and output and `--json` turn questions off as well.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Done |
| 1 | Failed, or done only in part. `doctor`, `startup status`, `clean` and `builds` also return it when they found a problem |
| 78 | `daemon` only: `config.json` is not valid, so a service manager should not restart it |
| 130 | Canceled with Ctrl+C or a signal. `watch` and `daemon` return 0, because that is how they are stopped |

## JSON

With `--json`, standard output carries one JSON document, except for `watch` and `daemon`, which write one object per line until they end. Standard error carries one JSON object per line:

```json
{"info":"Downloading runner..."}
{"warning":"Repository visibility is unknown."}
{"error":{"code":"not_found","message":"Unknown runner."}}
```

Messages are for people and can change. Codes keep their meaning:

| Code | Meaning |
| --- | --- |
| `failed` | An expected failure without a code of its own |
| `invalid_argument` | An option or argument is wrong |
| `input_required` | The command would have to ask; the message names the option to pass |
| `not_found` | No such runner or run |
| `invalid_configuration` | `config.json` cannot be read or is not valid |
| `github` | `gh` is missing or signed out, or GitHub refused or did not answer |
| `daemon` | The daemon cannot be reached or refused the command |
| `partial` | Some of several runners were added, paused or resumed; standard output says which |
| `canceled` | Canceled with Ctrl+C or a signal |
| `unexpected` | A fault in BuildPane or the system |

`runner add` returns `added` and `failed`. `runner remove`, `update`, `pause`, `resume` and `cancel` return `runner` and a `status`: `removed`, `updated`, `paused`, `resumed`, `canceling` or `no_job`; `pause_saved` and `resume_saved` mean that a local `watch` applies the change within a few seconds. `rerun` returns `runId` and `status`.

## Commands

| Command | `--json` | Changes |
| --- | --- | --- |
| `watch` | Stream | Supervises the runners unless a daemon does; nothing with `--machine` |
| `daemon` | Stream | Supervises the runners |
| `start` | Yes | Starts the daemon |
| `stop` | No | Stops the daemon after active jobs; `--force` cancels them |
| `status` | Yes | Nothing |
| `init` | No | Installs and registers a runner, and startup if asked |
| `runner add` | Yes | Installs and registers runners |
| `runner discover` | Yes | Nothing, unless repositories are picked in a terminal |
| `runner import` | No | Adds an installed runner to `config.json` and installs job hooks |
| `runner list` | Yes | Nothing |
| `runner remove` | Yes | Unregisters a runner and deletes its folder if BuildPane created it |
| `runner update` | Yes | Replaces the runner's program files |
| `runner pause` | Yes | Stops the runner, or with `--all` every one, after its job, until resumed |
| `runner resume` | Yes | Starts a paused runner, or with `--all` every one |
| `runner cancel` | Yes | Cancels the runner's job |
| `clean` | Yes | Deletes old work folders and logs; `--dry-run` only lists them |
| `builds` | Yes | Nothing |
| `workflow list` | Yes | Nothing |
| `workflow run` | Yes | Starts a workflow on GitHub |
| `history` | Yes | Nothing |
| `logs` | Yes | Nothing |
| `stats` | Yes | Nothing |
| `rerun` | Yes | Reruns failed jobs on GitHub |
| `relay` | No | Nothing; connects a dashboard on another machine to the daemon here |
| `mcp` | No | Only what the assistant asks for and `mcp.allowActions` permits |
| `startup enable` | No | Starts BuildPane with the system |
| `startup disable` | No | Undoes that |
| `startup status` | Yes | Nothing |
| `version` | Yes | Nothing; `--check` asks GitHub for a newer version |
| `doctor` | Yes | Nothing; `--test-notification` shows a notification |
