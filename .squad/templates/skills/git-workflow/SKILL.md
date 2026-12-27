---
name: "git-workflow"
description: "BuildPane branching model: develop on dev, promote to main through a reviewed PR"
domain: "version-control"
confidence: "high"
source: "owner-decision"
---

## Branch policy

BuildPane keeps only `dev` and `main`. All development lands on `dev`.
Do not create feature, issue, agent, or recovery branches, or branch-backed worktrees.
Never push directly to `main`. Promotion is a reviewed pull request from `dev` to `main`.

`.github/copilot-instructions.md` is authoritative for branches, review, and merging.
It overrides generic Squad templates that recommend per-issue branches or worktrees.

## Development

1. Work on the existing `dev` checkout. Inspect `git status` first and preserve changes
   that belong to the user or another agent. Run one writer at a time.
2. Fetch `origin` and fast-forward `dev`. If histories diverge, merge; never reset or
   force-push `dev`.
3. Make one focused change, run the Release build and the tests, and commit only the
   intended files.
4. Push to `origin/dev`, confirm the published head, and check that CI passes on it.

A cloud session that can push only to its own assigned branch opens a pull request
from that branch into `dev`. Delete the branch once the pull request is merged.

## Promotion

Open a pull request from `dev` to `main` and follow "Review and merge" in
`.github/copilot-instructions.md`. Use a merge commit, not a squash, so that `dev` and
`main` keep a shared history. Never delete `dev`.
