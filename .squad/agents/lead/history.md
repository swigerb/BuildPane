# Lead — History

## Core Context

- **Role:** Lead / Architect
- **Joined:** 2026-12-23

## Learnings

<!-- Append new learnings below -->

- **2026-12-23:** The scaffold and contracts are in place; design is in `docs/architecture.md`. Read the `actions/runner` source before designing around it: any interrupt cancels the active job, bash script paths are unquoted (no whitespace in runner paths), and `Process.Signal` supports only SIGKILL on Windows.
