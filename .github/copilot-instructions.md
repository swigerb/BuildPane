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

## Review and merge

An agent may merge a pull request into `dev` when all of these hold:

1. Every check on the head commit has passed.
2. A reviewer that did not write the change has reviewed that exact commit and has no
   outstanding findings. A new commit needs a new review.
3. The merge is pinned to the reviewed commit SHA.

A pull request from `dev` to `main` needs the same, and the owner merges it. GitHub enforces
this on `main`: the CI builds and the `independent-review` commit status must be successful.
Whoever reviewed the commit records the result on it, and never before the review is done:

```sh
gh api repos/swigerb/BuildPane/statuses/<reviewed-sha> -f state=success \
  -f context=independent-review -f description="<reviewer>: no findings" -f target_url="<review-url>"
```

Use `state=failure` when there are findings. Do not bypass the `main` rules; only the owner may.
Say in the pull request what was validated and what was not. Release tags, package publishing,
and repository settings stay with the owner.
