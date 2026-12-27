# BuildPane guidance

## Shared project instructions

Claude and GitHub Copilot follow the same rules, including the branch and merge policy.
The full set is imported here:

@.github/copilot-instructions.md

## Model routing for Claude

This is the owner's standing model directive for Claude only. It overrides the model
entries in `.squad/config.json`, the charters, and `.claude/agents/`. GitHub Copilot
ignores this section and keeps using `.squad/config.json`.

| Squad role | Model | `model` value for the `Agent` tool |
|---|---|---|
| Coordinator (Squad) | Claude Opus 5.6 | set by `model` in `.claude/settings.json` |
| Lead | Claude Opus 5.6 | `opus` |
| Runner, UI, Platform, Tester, Rai, Ralph, and Fact Checker | Claude Sonnet 5.6 | `sonnet` |
| Scribe | Claude Haiku 5.5 | `haiku` |
| Any member, for documentation-only work that changes no code or tests | Claude Haiku 5.5 | `haiku` |

The documentation row wins over the member's own row. Always pass `model` when spawning a
member, even where the generated coordinator text says to omit it. Do not raise a member to a more expensive model unless the user asks.

<!-- squad:begin (managed by Squad; do not edit between markers) -->
## Squad

This project uses Squad. Run `claude --agent squad --mcp-config .mcp.json` (interactive Claude Code does not load project-scoped `.mcp.json` servers until approved, so pass the config explicitly; or delegate to the `squad` subagent) to work with the team defined in `.squad/team.md`. Shared state is served by the `squad_state` MCP server in `.mcp.json`.
<!-- squad:end -->
