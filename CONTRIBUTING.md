# Contributing to Lilypad Mod Manager

Thanks for helping. Before you change anything, read [AGENTS.md](AGENTS.md). It is written for coding agents
and people alike, and covers:

- what the project is and the product decisions already made,
- how to build and test it (.NET 11 SDK and Rust),
- the rules every change follows,
- how to claim work and hand it off when several people or agents work at once.

What is done and what is open is in [docs/agents/STATUS.md](docs/agents/STATUS.md).

In short:

```bash
git submodule update --init --depth 1 extern/SMAPI
dotnet build NexusMods.App.sln
dotnet test --solution NexusMods.App.sln --no-build --treenode-filter "/**[(RequiresNetworking!=True)&(FlakeyTest!=True)]"
```

Work on a branch and open a pull request against `main`. Keep each pull request to one goal and describe, in
plain language, what changed for the user and how you tested it.

The upstream developer docs in [docs/developers](docs/developers/index.md) still explain the app's internals,
but parts of them (storage, game hashes) are out of date; AGENTS.md says which.
