# Restore the Windows installer’s native runtime files

- **Branch:** `lilypad/windows-native-packaging`
- **PR:** #69
- **Status item:** v0.0.3 Windows release blocker
- **Last updated:** 2026-12-08

## Goal

Ship the Rust core and 7-Zip in the Windows packages, and make CI verify the generated installer before uploading it. Leave Linux and the public releases unchanged.

## State

- Verified on `a4ee5f4409d68044fc77cc44a5c80a3cf95b8af9`: packaging run `47956270284` logged `NETSDK1236` for the three files; neither the extracted installer nor the bundle manifest contains them. In the prior installer all three are loose files. The regular tests did not cover the installer.
- The Windows publish items now explicitly stay outside the single-file bundle. The setup job installs the resulting installer, checks the installed file paths, creates and reopens a database, and runs an archive round trip with the installed 7-Zip. XML and YAML parsed locally; the native installer smoke is pending Windows CI.
- No Rust migration or schema change.

## Next steps

1. Check Windows packaging and test CI on the PR merge tree. After a green merge, run the packaging workflow on the exact integrated commit before handing it back for the release rebuild.

## Files and areas touched

Windows publish item metadata and the Windows packaging workflow.
