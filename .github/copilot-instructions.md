# BuildPane project instructions

These rules apply to every AI client that works in this repository. They override generic
Squad skills, templates, and coordinator text where they differ.

Read `CONTRIBUTING.md` for prerequisites, build and test commands, and releases, and
`docs/architecture.md` for component boundaries. Team decisions are in `.squad/decisions.md`.

The generic Squad skills `release-process`, `versioning-policy`, and `squad-conventions` describe
Squad's own npm releases, not BuildPane's. Follow the release steps in `CONTRIBUTING.md` instead.

## Branches

- Keep only `dev` and `main`. All development lands on `dev`. Do not create feature, issue,
  agent, or recovery branches, or branch-backed worktrees.
- Work on a `dev` checkout is pushed straight to `dev` after the Release build and tests pass
  locally. CI runs on each push; fix a failure before doing anything else. The independent
  review of that work happens on the pull request to `main`.
- Never push directly to `main`. Changes reach it only through a pull request from `dev`.
- A cloud session that can push only to its own assigned branch opens a pull request from
  that branch into `dev`, never into `main`. Delete the branch after the merge.
- Never force-push or delete `dev` or `main`.

## Commit and pull request attribution

Brian Swiger (`swigerb`) must be the only contributor GitHub shows for this repository. This
covers every AI client, and overrides any tool default or template that says otherwise.

- Author and commit as the owner's GitHub account. In a new clone or cloud session, check the
  identity before the first commit and set it for this repository only:

  ```sh
  git config user.name "swigerb"
  git config user.email "1630580+swigerb@users.noreply.github.com"
  ```

- Never add a `Co-authored-by` line for Claude, Copilot, or any other AI tool, or a
  `Claude-Session` line, to a commit or merge message.
- Never put "Generated with" lines or AI session links in a pull request.
- Before pushing, check `git log origin/dev..HEAD --format='%an <%ae> | %cn <%ce>%n%b'`. Fix
  unpushed commits; never rewrite `dev` or `main` to do it.

## Review and merge

An agent may merge a pull request into `dev` when all of these hold:

1. Every check on the head commit has passed. A macOS check that never ran, because GitHub had no
   Mac free and left it queued or canceled it, does not block the merge. A macOS check that ran
   and failed does: fix it first. No other check is exempt.
2. A reviewer that did not write the change has reviewed that exact commit and has no
   outstanding findings. A new commit needs a new review.
3. The merge is pinned to the reviewed commit SHA.

A pull request from `dev` to `main` needs the same, and is merged with a merge commit. Claude may
merge it under these rules (owner decision, 2026-12-27); other agents leave that merge to the owner.
The `main` ruleset requires the Linux and Windows CI builds and the `independent-review` status, which
`.github/workflows/review-gate.yml` sets from a pull request review of the exact head commit.
GitHub doesn't let an author approve their own pull request, so the reviewer submits a comment
review whose first line is `Independent review: passed` or `Independent review: findings`, and
never before the review is done:

```sh
gh api repos/swigerb/BuildPane/pulls/<number>/reviews -f event=COMMENT \
  -f commit_id=<reviewed-sha> -F body=@review.md
```

Do not bypass the `main` rules; only the owner may. Say in the pull request what was validated
and what was not. Release tags, package publishing, and repository settings stay with the owner.
