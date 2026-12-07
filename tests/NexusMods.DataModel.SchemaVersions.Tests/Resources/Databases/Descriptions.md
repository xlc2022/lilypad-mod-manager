## Database Descriptions
This is a document that provides information about each of the database snapshots
in this test project. Please keep this stable sorted by date.

## Adding new test data
To add new data, set up the app in the state you want to capture. Next log out of
the app. This is critical as it will clear out your personal data from the database (via excise).

Next export the database with the CLI (`datamodel export -o <name>.zip`) and place the zip in the
`Resources/Databases` folder with a name that includes the date of the snapshot. The tests import the
`database.mdbx` export inside the zip into a new database.

The snapshots below were taken with MnemonicDB 0.28.2 on RocksDB and converted to exports when the
database moved to Rust (2026-12); their contents are unchanged.

Finally, update the `Descriptions.md` file with the new data.

## Descriptions

| Date       | Database Name               | Description                                                                                                          |
|------------|-----------------------------|----------------------------------------------------------------------------------------------------------------------|
| 2024-11-04 | `SDV.4_11_2024.zip` | A snapshot of SDV managed and with the "Stardew Valley VERY Expanded" collection installed.                          |
| 2025-02-05 | `SDV.2_5_2025.zip`  | A snapshot of SDV from 0.7.2 with a few mods installed, no collections, before removing game files from the loadout. |
| 2025-02-06 | `Issue-2608.zip`    | A snapshot for testing Issue [#2608](https://github.com/Nexus-Mods/NexusMods.App/issues/2608)                        |
| 2025-02-13 | `Migration-5.zip`   | For testing migration 5                                                                                              |
| 2025-02-17 | `Migration-6.zip`   | For testing migration 6                                                                                              |
| 2025-05-26 | `Migration-7.zip`   | For testing migration 7                                                                                              |
