//! The schema version and the migration log (`MigrationService` in `NexusMods.DataModel.SchemaVersions`).
//!
//! The database records the number of the last migration it has been through on one `SchemaVersion` entity, and
//! one `MigrationLogItem` per migration. A new database is set up at the newest migration without running any
//! (the log items say `WasRun = false`); an existing one runs, in order, every migration with a larger number. The
//! migrations themselves are app code; this module decides which are due and writes their bookkeeping in the same
//! transaction as each migration's own changes.

use crate::attrs::AttributeCache;
use crate::key::*;
use crate::store::{assert, attribute_datoms_in, Error, Result, Snapshot, Store, TxResult};

/// `SchemaVersion.CurrentVersion` (UInt16).
pub const CURRENT_VERSION: &str =
    "NexusMods.DataModel.SchemaVersioning.SchemaVersionModel/CurrentVersion";
/// `MigrationLogItem.RunAt` (Int64 ticks).
pub const LOG_RUN_AT: &str = "NexusMods.DataModel.SchemaVersions.MigrationLogItem/RunAt";
/// `MigrationLogItem.MigrationId` (UInt16).
pub const LOG_MIGRATION_ID: &str =
    "NexusMods.DataModel.SchemaVersions.MigrationLogItem/MigrationId";
/// `MigrationLogItem.WasRun` (UInt8 boolean).
pub const LOG_WAS_RUN: &str = "NexusMods.DataModel.SchemaVersions.MigrationLogItem/WasRun";

/// Temporary ids for the entities this module creates, far above the ones the app's transactions count up from.
const TEMP_BASE: u64 = make_entity_id(
    PARTITION_TEMP,
    ((PARTITION_ENTITY as u64) << 40) | 0xFF_FFFF_0000,
);

/// The schema version entity and its version (0 and no entity for a database without one).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SchemaState {
    pub entity: Option<u64>,
    pub version: u16,
}

/// What to do with a database, given the migrations the app knows.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MigrationPlan {
    /// The version the database is at now.
    pub current: u16,
    /// The migrations to run, in order: every known one with a larger number.
    pub pending: Vec<u16>,
    /// The database was made by a newer app: it is past every migration this app knows.
    pub newer: bool,
}

/// The ids of the bookkeeping attributes.
struct Ids {
    version: u16,
    run_at: u16,
    migration_id: u16,
    was_run: u16,
}

impl Ids {
    fn of(attrs: &AttributeCache) -> Result<Ids> {
        let id = |symbol: &str| {
            attrs.id_of(symbol).ok_or_else(|| {
                Error::Invalid(format!(
                    "the attribute {symbol} is not declared in the database"
                ))
            })
        };
        Ok(Ids {
            version: id(CURRENT_VERSION)?,
            run_at: id(LOG_RUN_AT)?,
            migration_id: id(LOG_MIGRATION_ID)?,
            was_run: id(LOG_WAS_RUN)?,
        })
    }
}

fn state_in(
    table: &redb::ReadOnlyTable<crate::store::GlobalKey, &'static [u8]>,
    attrs: &AttributeCache,
) -> Result<SchemaState> {
    let Some(attribute) = attrs.id_of(CURRENT_VERSION) else {
        return Ok(SchemaState {
            entity: None,
            version: 0,
        });
    };
    let datoms = attribute_datoms_in(table, attribute, IndexType::AevtCurrent)?;
    match datoms.as_slice() {
        [] => Ok(SchemaState {
            entity: None,
            version: 0,
        }),
        [d] => {
            let bytes: [u8; 2] = d
                .value
                .get(..2)
                .and_then(|b| b.try_into().ok())
                .ok_or_else(|| {
                    Error::Invalid("the schema version is not a 16-bit number".into())
                })?;
            Ok(SchemaState {
                entity: Some(d.e()),
                version: u16::from_le_bytes(bytes),
            })
        }
        _ => Err(Error::Invalid(format!(
            "the database has {} schema versions; it must have one",
            datoms.len()
        ))),
    }
}

/// The datoms that record migration `id` in the log, with `was_run`, and (if `set_version`) move the version.
fn bookkeeping(
    ids: &Ids,
    state: SchemaState,
    id: u16,
    was_run: bool,
    ticks: i64,
    temp: u64,
    set_version: bool,
) -> Vec<Datom> {
    let mut datoms = vec![
        assert(
            temp,
            ids.migration_id,
            ValueTag::UInt16,
            id.to_le_bytes().to_vec(),
        ),
        assert(
            temp,
            ids.run_at,
            ValueTag::Int64,
            ticks.to_le_bytes().to_vec(),
        ),
        assert(temp, ids.was_run, ValueTag::UInt8, vec![was_run as u8]),
    ];
    if set_version {
        let entity = state.entity.unwrap_or(TEMP_BASE);
        datoms.push(assert(
            entity,
            ids.version,
            ValueTag::UInt16,
            id.to_le_bytes().to_vec(),
        ));
    }
    datoms
}

impl Snapshot {
    /// The schema version this view holds.
    pub fn schema_state(&self, attrs: &AttributeCache) -> Result<SchemaState> {
        state_in(&self.table, attrs)
    }
}

impl Store {
    /// Which of the `known` migrations the database still needs.
    pub fn migration_plan(&self, known: &[u16]) -> Result<MigrationPlan> {
        let state = self.snapshot()?.schema_state(&self.attributes())?;
        let mut pending: Vec<u16> = known
            .iter()
            .copied()
            .filter(|&m| m > state.version)
            .collect();
        pending.sort_unstable();
        pending.dedup();
        let newer = state.version > known.iter().copied().max().unwrap_or(0);
        Ok(MigrationPlan {
            current: state.version,
            pending,
            newer,
        })
    }

    /// Sets up a new database at the newest of the `known` migrations and logs each as not run
    /// (`MigrationService.InitialSetup`). With no `known` migrations this changes nothing. Refused for a
    /// database that already has a version.
    pub fn initial_schema(&self, known: &[u16]) -> Result<TxResult> {
        let mut known: Vec<u16> = known.to_vec();
        known.sort_unstable();
        known.dedup();
        // With no migrations yet, the database stays at version 0 and nothing is logged.
        let newest = known.last().copied().unwrap_or(0);
        let ticks = (self.options.clock)();
        self.transact_with(&[], |tx| {
            let ids = Ids::of(tx.attrs())?;
            let state = state_in(tx.before(), tx.attrs())?;
            if state.version != 0 {
                return Err(Error::Invalid(
                    "cannot set up the schema of a database that already has a schema version"
                        .into(),
                ));
            }
            for (i, &m) in known.iter().enumerate() {
                for d in bookkeeping(
                    &ids,
                    state,
                    m,
                    false,
                    ticks,
                    TEMP_BASE + 1 + i as u64,
                    m == newest,
                ) {
                    tx.log_datom(&d)?;
                }
            }
            Ok(())
        })
    }

    /// Commits the changes of migration `id` together with its log item and the new schema version. Refused
    /// unless `id` is newer than the database's version.
    pub fn transact_migration(&self, datoms: &[Datom], id: u16) -> Result<TxResult> {
        let ticks = (self.options.clock)();
        self.transact_with(datoms, |tx| {
            let ids = Ids::of(tx.attrs())?;
            let state = state_in(tx.before(), tx.attrs())?;
            if id <= state.version {
                return Err(Error::Invalid(format!(
                    "migration {id} is not newer than the database's schema version {}",
                    state.version
                )));
            }
            for d in bookkeeping(&ids, state, id, true, ticks, TEMP_BASE + 1, true) {
                tx.log_datom(&d)?;
            }
            Ok(())
        })
    }
}
