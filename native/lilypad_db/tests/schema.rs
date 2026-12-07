//! The schema version and the migration log.

use lilypad_db::key::*;
use lilypad_db::schema::*;
use lilypad_db::store::*;

const ENTITY_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ENTITY as u64) << 40;
const ATTRIBUTE_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ATTRIBUTE as u64) << 40;

fn store() -> Store {
    let store = Store::in_memory(StoreOptions {
        durable: false,
        clock: Box::new(|| 638_000_000_000_000_000),
    })
    .unwrap();
    for (symbol, tag) in [
        (CURRENT_VERSION, ValueTag::UInt16),
        (LOG_RUN_AT, ValueTag::Int64),
        (LOG_MIGRATION_ID, ValueTag::UInt16),
        (LOG_WAS_RUN, ValueTag::UInt8),
        ("Test/Name", ValueTag::Utf8),
    ] {
        let e = ATTRIBUTE_TEMP | 1;
        store
            .transact(&[
                assert(e, 1, ValueTag::Ascii, symbol.as_bytes().to_vec()),
                assert(e, 2, ValueTag::UInt8, vec![tag as u8]),
            ])
            .unwrap();
    }
    store
}

fn version(store: &Store) -> SchemaState {
    store
        .snapshot()
        .unwrap()
        .schema_state(&store.attributes())
        .unwrap()
}

/// (migration id, was run) of every log item, by migration id.
fn log(store: &Store) -> Vec<(u16, bool)> {
    let attrs = store.attributes();
    let id_attr = attrs.id_of(LOG_MIGRATION_ID).unwrap();
    let run_attr = attrs.id_of(LOG_WAS_RUN).unwrap();
    let snapshot = store.snapshot().unwrap();
    let mut out = Vec::new();
    for e in 0..64u64 {
        let datoms = snapshot
            .entity(make_entity_id(PARTITION_ENTITY, e))
            .unwrap();
        let id = datoms.iter().find(|d| d.a() == id_attr);
        let run = datoms.iter().find(|d| d.a() == run_attr);
        if let (Some(id), Some(run)) = (id, run) {
            out.push((
                u16::from_le_bytes(id.value[..2].try_into().unwrap()),
                run.value[0] == 1,
            ));
        }
    }
    out.sort_unstable();
    out
}

#[test]
fn a_new_database_starts_at_the_newest_migration() {
    let store = store();
    assert_eq!(
        version(&store),
        SchemaState {
            entity: None,
            version: 0
        }
    );

    store.initial_schema(&[3, 1, 2]).unwrap();
    assert_eq!(version(&store).version, 3);
    assert_eq!(log(&store), vec![(1, false), (2, false), (3, false)]);
    assert_eq!(
        store.migration_plan(&[1, 2, 3]).unwrap(),
        MigrationPlan {
            current: 3,
            pending: vec![],
            newer: false
        }
    );

    // A second setup is refused.
    assert!(store.initial_schema(&[1, 2, 3]).is_err());
}

#[test]
fn migrations_run_in_order_with_their_changes() {
    let store = store();
    store.initial_schema(&[1, 2]).unwrap();
    let plan = store.migration_plan(&[4, 1, 2, 3]).unwrap();
    assert_eq!(
        plan,
        MigrationPlan {
            current: 2,
            pending: vec![3, 4],
            newer: false
        }
    );

    let name = store.attributes().id_of("Test/Name").unwrap();
    let result = store
        .transact_migration(
            &[assert(
                ENTITY_TEMP | 1,
                name,
                ValueTag::Utf8,
                b"moved".to_vec(),
            )],
            3,
        )
        .unwrap();
    assert_eq!(version(&store).version, 3);
    // The migration's own change is in the same transaction.
    let tx = store.snapshot().unwrap().transaction(result.tx_id).unwrap();
    assert!(tx.iter().any(|d| d.a() == name && d.value == b"moved"));

    // The version entity is reused, not duplicated.
    let entity = version(&store).entity;
    store.transact_migration(&[], 4).unwrap();
    assert_eq!(version(&store), SchemaState { entity, version: 4 });
    assert_eq!(
        log(&store),
        vec![(1, false), (2, false), (3, true), (4, true)]
    );

    // An old migration can't run again.
    assert!(store.transact_migration(&[], 4).is_err());
    assert!(store.transact_migration(&[], 2).is_err());
}

#[test]
fn a_database_from_a_newer_app_is_reported() {
    let store = store();
    store.initial_schema(&[1, 2, 9]).unwrap();
    let plan = store.migration_plan(&[1, 2]).unwrap();
    assert_eq!(
        plan,
        MigrationPlan {
            current: 9,
            pending: vec![],
            newer: true
        }
    );
}

#[test]
fn an_app_without_migrations_keeps_new_databases_at_version_zero() {
    let store = store();
    store.initial_schema(&[]).unwrap();
    assert_eq!(version(&store).version, 0);
    assert!(log(&store).is_empty());
    assert_eq!(
        store.migration_plan(&[]).unwrap(),
        MigrationPlan {
            current: 0,
            pending: vec![],
            newer: false
        }
    );
    // Its first migration then runs on such a database.
    assert_eq!(store.migration_plan(&[1]).unwrap().pending, vec![1]);
}

#[test]
fn a_database_with_migrations_is_newer_than_an_app_without_any() {
    let store = store();
    store.initial_schema(&[1, 2]).unwrap();
    assert!(store.migration_plan(&[]).unwrap().newer);
}
