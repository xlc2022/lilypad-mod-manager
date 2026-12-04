# Port the System dependency upgrades on .NET 9

- **Branch:** `lilypad/system-dependency-upgrades`
- **PR:** #8 (draft replacement for Dependabot #4)
- **Status item:** Housekeeping — Dependabot PR #4
- **Last updated:** 2026-12-04

## Goal

Upgrade System.CommandLine to 3.0.0, System.Reactive to 7.0.0, and System.Linq.Async to 7.0.1 without changing the supported runtime or CLI behavior.

## Decisions

- Keep .NET 9 and central package management. Do not change or merge #4 during the port.
- Verify each dependency independently before testing the combined change.

## State

- Verified on #4: Linux AppImage and Windows packaging compile failures in `NexusMods.SingleProcess` (removed CommandLine beta APIs); the Linux/Windows clean-test matrix jobs were cancelled, not failed.
- Verified published NuGet assets: CommandLine has a .NET Standard 2.0 build, Reactive a .NET 8 build, and Linq.Async a .NET Standard 2.1 build with the `System.Linq.AsyncEnumerable` compatibility package as a dependency.
- Reproduced the same API errors with only the CommandLine pin changed: `dotnet build src/NexusMods.SingleProcess` on SDK 9.0.321. The port compiles on the same SDK with only CommandLine upgraded; CLI behavior tests are on the branch, but a completed run has not been retained.
- Reactive-only: `NexusMods.Backend.Tests` built on .NET 9, and the three `JobProgressReportingTests` passed under TUnit.
- Async LINQ-only: backend tests and data model compiled on .NET 9. Seventeen extraction cases passed; two cases could not execute bundled `7zz` because this Nix sandbox lacks `/lib64/ld-linux-x86-64.so.2`. Set the interpreter and glibc runpath on the temporary output copy, not the tracked binary, before rerunning.
- Both remaining pins are now on the branch. A sandbox restart interrupted combined verification; draft workflow checks marked skipped are not evidence of a pass.

## Next steps

1. Run `dotnet test tests/NexusMods.CLI.Tests --filter 'FullyQualifiedName~CommandLineConfiguratorTests|FullyQualifiedName~StartupModeTests|FullyQualifiedName~ProtocolInvocationTests'` on .NET 9. Check help, explicit boolean values and the absent default, parser errors, verb return codes, and protocol dispatch.
2. Finish the Async LINQ-only check with `NexusMods.Backend.Tests` extraction tests and a data model build. Add both pins and any necessary call-site fixes, rerun focused tests together, and mark #8 ready only after local checks.

## Files and areas touched

`Directory.Packages.props` (hot file), `src/NexusMods.SingleProcess`, app startup and CLI tests; Rx/Ix call sites only as needed.

## Traps and open questions

NuGet target compatibility alone does not prove API or runtime compatibility with the rest of the graph. Test both old and new code paths before making the draft ready.
