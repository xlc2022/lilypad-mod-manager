# Document Lyrica's Git identity

- **Branch:** `lilypad/lyrica-git-identity`
- **PR:** Draft claim on this branch
- **Status item:** none (repository guidance)
- **Last updated:** 2026-12-06

## Goal

Document the owner's decision that new commits made by Lyrica use `lyrica-lilypad` for both author and
committer, including merge commits Lyrica creates. Keep the owner identity for other agents.

## Decisions

- Owner-confirmed: apply this identity prospectively, including to this PR. Do not rewrite published history.
- Leave the no-attribution and green merge-commit rules unchanged.

## State

- No overlapping claim: PR #31 touches packaging CI and its own handoff, not `AGENTS.md`.
- Verified the effective author and committer with `git var GIT_AUTHOR_IDENT` and `git var GIT_COMMITTER_IDENT`.
- This first push claims the work; the policy edit is next.

## Next steps

1. Update the commit rule in `AGENTS.md`, review the diff, and update this note before requesting review.

## Files and areas touched

`AGENTS.md` and this handoff note.

## Traps and open questions

Git environment variables can override config. Check the effective author and committer, not only config.
No product tests or real-machine checks are needed for this docs-only change.
