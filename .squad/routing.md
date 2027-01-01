# Work Routing

How to decide who handles what.

## Routing Table

| Work Type | Route To | Examples |
|-----------|----------|----------|
| Architecture, contracts, review | Lead | Domain models, IPC protocol, security model |
| Runner lifecycle and telemetry | Runner | Downloader, registrar, supervisor, hooks, parser, history |
| CLI and terminal UI | UI | Commands, wizard, dashboard, hotkeys |
| OS integration | Platform | Startup managers, IPC bridge, host metrics |
| Tests, CI/CD, packaging, docs | Tester | Unit and end-to-end tests, workflows, README |

## Copilot model routing

- Lead keeps `claude-opus-5.6`; development and testing keep `mai-code-2.1`.
- Scribe always uses `mai-code-2-flash`, from `agentModelOverrides.scribe`.
- A documentation-only assignment uses `mai-code-2-flash`, even when assigned to a developer
  such as Tester or another role with a model override. It takes precedence over the agent
  override and default for that assignment only. Keep the accountable owner; do not reroute
  solely to change the model.
- Mixed work that changes code or tests as well as documentation uses the accountable
  agent's normal model, not the documentation-only model. Separate documentation-only
  spawns may use `mai-code-2-flash`; do not split a single mixed assignment merely to
  downgrade its model.
- These rules are for GitHub Copilot; Claude Code keeps its own model routing.

## Issue Routing

| Label | Action | Who |
|-------|--------|-----|
| `squad` | Triage: analyze issue, assign `squad:{member}` label | Lead |
| `squad:{name}` | Pick up issue and complete the work | Named member |

### How Issue Assignment Works

1. When a GitHub issue gets the `squad` label, the **Lead** triages it — analyzing content, assigning the right `squad:{member}` label, and commenting with triage notes.
2. When a `squad:{member}` label is applied, that member picks up the issue in their next session.
3. Members can reassign by removing their label and adding another member's label.
4. The `squad` label is the "inbox" — untriaged issues waiting for Lead review.

## Rules

1. **Eager by default** — spawn all agents who could usefully start work, including anticipatory downstream work.
2. **Scribe always runs** after substantial work, always as `mode: "background"`. Never blocks.
3. **Quick facts → coordinator answers directly.** Don't spawn an agent for "what port does the server run on?"
4. **When two agents could handle it**, pick the one whose domain is the primary concern.
5. **"Team, ..." → fan-out.** Spawn all relevant agents in parallel as `mode: "background"`.
6. **Anticipate downstream work.** If a feature is being built, spawn the tester to write test cases from requirements simultaneously.
7. **Issue-labeled work** — when a `squad:{member}` label is applied to an issue, route to that member. The Lead handles all `squad` (base label) triage.
