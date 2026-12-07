# Handoff notes

One file per task in progress, named after the branch topic: `docs/agents/handoff/<short-topic>.md`.
Copy [TEMPLATE.md](TEMPLATE.md) to start one, commit it with your first push, and keep it current.

A note lets the next agent (or a second agent working in parallel) pick up the task without asking anyone.
Write it for a reader with no access to your session: facts, paths, commands, and decisions, not a diary.

Delete the note when its work merges, and move the item in [STATUS.md](../STATUS.md) to Done.
Knowledge that outlives the task goes into [AGENTS.md](../../AGENTS.md) instead.

When a task moves code to Rust, say in the note whether the old C# code is still there. Keeping it for parity tests
while coding is fine; the PR that finishes the task deletes it (no fallbacks, see [AGENTS.md](../../AGENTS.md)).
