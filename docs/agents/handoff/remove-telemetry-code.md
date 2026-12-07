# Delete the disabled telemetry code

- **Branch:** `claude/project-thread-kabkxz`
- **PR:** see the open PR with this title
- **Status item:** none (owner request, 2026-12-07, from the architecture discussion)
- **Last updated:** 2026-12-07

## Goal

No telemetry code is compiled into the app any more. Before this, tracking was forced off at startup but about
2,800 lines of it were still built and called from 30 files.

## Decisions

- Owner (2026-12-07): delete the telemetry code.
- Links to Nexus Mods no longer carry Matomo campaign parameters (`mtm_source=nexusmodsapp`, `mtm_campaign=...`).
  They were tracking too, and named the upstream app. `NexusModsUrlBuilder` moved to
  `NexusMods.Abstractions.NexusWebApi` and lost its `source` / `campaign` arguments.
- The hidden "allow usage data" box and its privacy policy button are gone from the welcome overlay.

## State

- Done and verified: solution builds; `NexusModsUrlBuilderTests` (moved to `NexusMods.Networking.NexusWebApi.Tests`),
  `NexusMods.UI.Tests`, `NexusMods.DataModel.SchemaVersions.Tests`, `NexusMods.Collections.Tests`,
  `NexusMods.CLI.Tests`, `NexusMods.Backend.Tests`, RedEngine and Larian game tests pass locally.
- Done but not verified: Stardew Valley snapshot files were edited by hand to drop the link parameters; those
  tests need tools the sandbox lacks, so CI is the check.
- Moving code to Rust? not applicable

## Next steps

1. Merge when CI is green, then delete this note.

## Files and areas touched

Deleted: `src/NexusMods.Telemetry`, `src/NexusMods.Abstractions.Telemetry`, `src/NexusMods.Sdk/Tracking`,
`src/NexusMods.Backend/Tracking`, `tests/NexusMods.Telemetry.Tests`, `src/NexusMods.App/TelemetryProvider.cs`.
Hot files: `NexusMods.App.sln` (three projects removed), `Directory.Packages.props` (OpenTelemetry packages
removed), `src/NexusMods.App/Services.cs`, `src/NexusMods.Backend/ServiceExtensions.cs`.

## Traps and open questions

- Two unused strings about "diagnostics and usage data" are still in `Language.resx`. Left alone because the
  `.resx` files are hot files; remove them in a localization clean-up.
- A saved `TrackingSettings` value may still sit in a user's settings store. Nothing reads it.
