# Fix the bugs from the December 2026 code read

- **Goal:** fix the 196 bugs found by reading the whole app (critical, high, medium, low). One pull request per area,
  one after another.
- **Areas:** applying and uninstalling (first PR), FOMOD, collections and setup import, loadout engine and pages (second
  PR), then per-game support, database and startup, Nexus Mods and stores, windows and settings.
- **State:** the open or merged pull requests from `claude/project-thread-98n801` are the state.
- **Migrations:** this work uses the numbers from `_0002_` on. Other branches that add one should say so.
