//! Transaction rules of the datom store, checked against what MnemonicDB 0.28.2 writes for the same transactions.

use lilypad_db::attrs::*;
use lilypad_db::key::*;
use lilypad_db::store::*;

const ENTITY_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ENTITY as u64) << 40;
const ATTRIBUTE_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ATTRIBUTE as u64) << 40;

fn options() -> StoreOptions {
    StoreOptions {
        durable: false,
        clock: Box::new(|| 638_000_000_000_000_000),
    }
}

fn u64v(v: u64) -> Vec<u8> {
    v.to_le_bytes().to_vec()
}

struct Attr {
    symbol: &'static str,
    tag: ValueTag,
    flags: u8,
    many: bool,
    no_history: bool,
}

fn attr(symbol: &'static str, tag: ValueTag) -> Attr {
    Attr {
        symbol,
        tag,
        flags: 0,
        many: false,
        no_history: false,
    }
}

/// Declares attributes the way `SimpleMigration.AddAttribute` does and returns their ids.
fn declare(store: &Store, attrs: &[Attr]) -> Vec<u16> {
    let mut datoms = Vec::new();
    for (i, a) in attrs.iter().enumerate() {
        let e = ATTRIBUTE_TEMP | (i as u64 + 1);
        datoms.push(assert(
            e,
            ATTR_UNIQUE_ID,
            ValueTag::Ascii,
            a.symbol.as_bytes().to_vec(),
        ));
        datoms.push(assert(
            e,
            ATTR_VALUE_TYPE,
            ValueTag::UInt8,
            vec![a.tag as u8],
        ));
        datoms.push(assert(
            e,
            ATTR_CARDINALITY,
            ValueTag::UInt8,
            vec![if a.many {
                CARDINALITY_MANY
            } else {
                CARDINALITY_ONE
            }],
        ));
        datoms.push(assert(e, ATTR_INDEXED, ValueTag::UInt8, vec![a.flags]));
        if a.no_history {
            datoms.push(assert(e, ATTR_NO_HISTORY, ValueTag::Null, vec![]));
        }
    }
    store.transact(&datoms).unwrap();
    let cache = store.attributes();
    attrs
        .iter()
        .map(|a| cache.id_of(a.symbol).unwrap())
        .collect()
}

fn slice(
    snapshot: &Snapshot,
    index: IndexType,
    from: KeyPrefix,
    from_v: &[u8],
    to: KeyPrefix,
    to_v: &[u8],
) -> Vec<Datom> {
    let f = Datom::new(from.with_index(index), from_v.to_vec()).to_key();
    let t = Datom::new(to.with_index(index), to_v.to_vec()).to_key();
    snapshot.slice(&f, &t, false).unwrap()
}

/// Every datom of an entity in one index (the whole index, filtered).
fn of_entity(store: &Store, index: IndexType, e: u64) -> Vec<Datom> {
    let s = store.snapshot().unwrap();
    let from = KeyPrefix::new(0, 0, TX_MIN, false, ValueTag::Null, index);
    let to = KeyPrefix::new(
        u64::MAX,
        u16::MAX,
        TX_MAX,
        true,
        ValueTag::Tuple2UShortUtf8I,
        index,
    );
    let all = slice(&s, index, from, &[], to, &[0xFF; 32]);
    all.into_iter().filter(|d| d.e() == e).collect()
}

fn values(datoms: &[Datom]) -> Vec<(u16, Vec<u8>, bool)> {
    datoms
        .iter()
        .map(|d| (d.a(), d.value.clone(), d.prefix.is_retract()))
        .collect()
}

#[test]
fn bootstrap_writes_the_built_in_attributes() {
    let store = Store::in_memory(options()).unwrap();
    assert_eq!(store.last_tx(), TX_MIN + 1);
    let cache = store.attributes();
    assert_eq!(
        cache.id_of("NexusMods.MnemonicDB.DatomStore/UniqueId"),
        Some(ATTR_UNIQUE_ID)
    );
    assert_eq!(
        cache.id_of("NexusMods.MnemonicDB.Transaction/Timestamp"),
        Some(ATTR_TX_TIMESTAMP)
    );
    assert!(cache.get(ATTR_UNIQUE_ID).is_unique());
    assert!(cache.get(ATTR_DOCUMENTATION).optional);
    assert_eq!(
        cache.get(ATTR_TX_TIMESTAMP).tag,
        Some(ValueTag::Int64 as u8)
    );
    // The bootstrap transaction has its timestamp.
    let tx = store.snapshot().unwrap().entity(TX_MIN + 1).unwrap();
    assert_eq!(
        values(&tx),
        vec![(
            ATTR_TX_TIMESTAMP,
            638_000_000_000_000_000i64.to_le_bytes().to_vec(),
            false
        )]
    );
}

#[test]
fn temporary_ids_become_new_ids_in_entities_and_references() {
    let store = Store::in_memory(options()).unwrap();
    let ids = declare(
        &store,
        &[
            attr("Test/Name", ValueTag::Utf8),
            attr("Test/Parent", ValueTag::Reference),
        ],
    );
    let (name, parent) = (ids[0], ids[1]);
    assert!(store.attributes().get(parent).is_reference());

    let child = ENTITY_TEMP | 2;
    let root = ENTITY_TEMP | 1;
    let r = store
        .transact(&[
            assert(root, name, ValueTag::Utf8, b"root".to_vec()),
            assert(child, name, ValueTag::Utf8, b"child".to_vec()),
            assert(child, parent, ValueTag::Reference, u64v(root)),
            // The smallest temporary id stands for the transaction itself.
            assert(
                make_entity_id(PARTITION_TEMP, 0),
                name,
                ValueTag::Utf8,
                b"tx".to_vec(),
            ),
        ])
        .unwrap();
    let get = |t: u64| r.remaps.iter().find(|(from, _)| *from == t).unwrap().1;
    let (root_id, child_id) = (get(root), get(child));
    assert_eq!(partition_of(root_id), PARTITION_ENTITY);
    assert_ne!(root_id, child_id);
    assert_eq!(get(make_entity_id(PARTITION_TEMP, 0)), r.tx_id);

    let child_datoms = store.snapshot().unwrap().entity(child_id).unwrap();
    assert_eq!(
        values(&child_datoms),
        vec![
            (name, b"child".to_vec(), false),
            (parent, u64v(root_id), false)
        ]
    );
    assert!(child_datoms.iter().all(|d| d.t() == r.tx_id));
    // References are in VAET.
    let vaet = of_entity(&store, IndexType::VaetCurrent, child_id);
    assert_eq!(values(&vaet), vec![(parent, u64v(root_id), false)]);
    // Ids continue in the next transaction.
    let r2 = store
        .transact(&[assert(ENTITY_TEMP | 1, name, ValueTag::Utf8, b"x".to_vec())])
        .unwrap();
    assert_eq!(r2.remaps[0].1, child_id.max(root_id) + 1);
    assert_eq!(r2.tx_id, r.tx_id + 1);
}

#[test]
fn replacing_a_value_moves_the_old_one_to_history() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, &[attr("Test/Size", ValueTag::UInt64)])[0];
    let r1 = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    let e = r1.remaps[0].1;
    let r2 = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(2))])
        .unwrap();

    assert_eq!(
        values(&of_entity(&store, IndexType::EavtCurrent, e)),
        vec![(a, u64v(2), false)]
    );
    let history = of_entity(&store, IndexType::EavtHistory, e);
    // The old value (first transaction) and its retraction (second transaction), in T order.
    assert_eq!(
        values(&history),
        vec![(a, u64v(1), false), (a, u64v(1), true)]
    );
    assert_eq!(history[0].t(), r1.tx_id);
    assert_eq!(history[1].t(), r2.tx_id);
    let log = store.snapshot().unwrap().transaction(r2.tx_id).unwrap();
    let mine: Vec<_> = log.iter().filter(|d| d.e() == e).cloned().collect();
    assert_eq!(values(&mine), vec![(a, u64v(1), true), (a, u64v(2), false)]);
}

#[test]
fn asserting_the_same_value_again_writes_nothing() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, &[attr("Test/Size", ValueTag::UInt64)])[0];
    let e = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap()
        .remaps[0]
        .1;
    let r = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    let log = store.snapshot().unwrap().transaction(r.tx_id).unwrap();
    // Only the transaction's own timestamp.
    assert_eq!(log.len(), 1);
    assert_eq!(log[0].a(), ATTR_TX_TIMESTAMP);
    assert!(of_entity(&store, IndexType::EavtHistory, e).is_empty());
}

#[test]
fn cardinality_many_keeps_every_value_once() {
    let store = Store::in_memory(options()).unwrap();
    let ids = declare(
        &store,
        &[
            Attr {
                many: true,
                ..attr("Test/Tags", ValueTag::Utf8)
            },
            attr("Test/Name", ValueTag::Utf8),
        ],
    );
    let (tags, name) = (ids[0], ids[1]);
    let e = store
        .transact(&[
            assert(ENTITY_TEMP | 1, tags, ValueTag::Utf8, b"a".to_vec()),
            assert(ENTITY_TEMP | 1, tags, ValueTag::Utf8, b"b".to_vec()),
        ])
        .unwrap()
        .remaps[0]
        .1;
    store
        .transact(&[
            assert(e, tags, ValueTag::Utf8, b"a".to_vec()),
            assert(e, tags, ValueTag::Utf8, b"c".to_vec()),
            assert(e, name, ValueTag::Utf8, b"z".to_vec()),
        ])
        .unwrap();
    // A value equal to another attribute's value is not a duplicate (0.28.2 dropped it).
    store
        .transact(&[assert(e, tags, ValueTag::Utf8, b"z".to_vec())])
        .unwrap();
    let current = of_entity(&store, IndexType::EavtCurrent, e);
    assert_eq!(
        values(&current),
        vec![
            (tags, b"a".to_vec(), false),
            (tags, b"b".to_vec(), false),
            (tags, b"c".to_vec(), false),
            (tags, b"z".to_vec(), false),
            (name, b"z".to_vec(), false)
        ]
    );
}

#[test]
fn retraction_and_no_history() {
    let store = Store::in_memory(options()).unwrap();
    let ids = declare(
        &store,
        &[
            Attr {
                flags: INDEXED_FLAG,
                ..attr("Test/Path", ValueTag::Utf8Insensitive)
            },
            Attr {
                no_history: true,
                ..attr("Test/LastSeen", ValueTag::Int64)
            },
        ],
    );
    let (path, seen) = (ids[0], ids[1]);
    let e = store
        .transact(&[
            assert(
                ENTITY_TEMP | 1,
                path,
                ValueTag::Utf8Insensitive,
                b"Mods/A.archive".to_vec(),
            ),
            assert(
                ENTITY_TEMP | 1,
                seen,
                ValueTag::Int64,
                5i64.to_le_bytes().to_vec(),
            ),
        ])
        .unwrap()
        .remaps[0]
        .1;
    assert_eq!(of_entity(&store, IndexType::AvetCurrent, e).len(), 1);
    store
        .transact(&[
            retract(
                e,
                path,
                ValueTag::Utf8Insensitive,
                b"Mods/A.archive".to_vec(),
            ),
            assert(e, seen, ValueTag::Int64, 6i64.to_le_bytes().to_vec()),
            // Retracting a value that is not there does nothing.
            retract(
                e,
                path,
                ValueTag::Utf8Insensitive,
                b"Mods/B.archive".to_vec(),
            ),
        ])
        .unwrap();
    assert_eq!(
        values(&of_entity(&store, IndexType::EavtCurrent, e)),
        vec![(seen, 6i64.to_le_bytes().to_vec(), false)]
    );
    assert!(of_entity(&store, IndexType::AvetCurrent, e).is_empty());
    // The path's history (assert + retract) is kept in every index it was in; LastSeen keeps none.
    let history = of_entity(&store, IndexType::EavtHistory, e);
    assert_eq!(
        values(&history),
        vec![
            (path, b"Mods/A.archive".to_vec(), false),
            (path, b"Mods/A.archive".to_vec(), true)
        ]
    );
    assert_eq!(of_entity(&store, IndexType::AvetHistory, e).len(), 2);
}

#[test]
fn unique_values() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(
        &store,
        &[Attr {
            flags: UNIQUE_FLAGS,
            ..attr("Test/Key", ValueTag::Utf8Insensitive)
        }],
    )[0];
    let e = store
        .transact(&[assert(
            ENTITY_TEMP | 1,
            a,
            ValueTag::Utf8Insensitive,
            b"Key".to_vec(),
        )])
        .unwrap()
        .remaps[0]
        .1;
    let before = store.last_tx();

    // Another entity with the same value, ignoring case: refused, and nothing is written.
    let err = store
        .transact(&[assert(
            ENTITY_TEMP | 1,
            a,
            ValueTag::Utf8Insensitive,
            b"KEY".to_vec(),
        )])
        .unwrap_err();
    assert_eq!(
        err,
        Error::UniqueConstraint {
            attribute: a,
            value: b"KEY".to_vec()
        }
    );
    assert_eq!(store.last_tx(), before);
    // The same value twice in one transaction is refused too.
    assert!(store
        .transact(&[
            assert(
                ENTITY_TEMP | 1,
                a,
                ValueTag::Utf8Insensitive,
                b"new".to_vec()
            ),
            assert(
                ENTITY_TEMP | 2,
                a,
                ValueTag::Utf8Insensitive,
                b"New".to_vec()
            ),
        ])
        .is_err());
    // Moving the value to another entity in one transaction is allowed.
    store
        .transact(&[
            retract(e, a, ValueTag::Utf8Insensitive, b"Key".to_vec()),
            assert(
                ENTITY_TEMP | 1,
                a,
                ValueTag::Utf8Insensitive,
                b"Key".to_vec(),
            ),
        ])
        .unwrap();
    assert!(of_entity(&store, IndexType::EavtCurrent, e).is_empty());
}

#[test]
fn reopening_a_file_keeps_ids_and_attributes() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("lilypad.db");
    let (a, e, tx) = {
        let store = Store::open(&path, StoreOptions::default()).unwrap();
        let a = declare(&store, &[attr("Test/Size", ValueTag::UInt64)])[0];
        let r = store
            .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(7))])
            .unwrap();
        (a, r.remaps[0].1, r.tx_id)
    };
    let store = Store::open(&path, StoreOptions::default()).unwrap();
    assert_eq!(store.last_tx(), tx);
    assert_eq!(store.attributes().id_of("Test/Size"), Some(a));
    let r = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(8))])
        .unwrap();
    assert_eq!(r.tx_id, tx + 1);
    assert_eq!(r.remaps[0].1, e + 1);
}

#[test]
fn ids_of_retracted_entities_are_not_reused() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, &[attr("Test/Size", ValueTag::UInt64)])[0];
    let e = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap()
        .remaps[0]
        .1;
    store
        .transact(&[retract(e, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    assert_eq!(
        store
            .snapshot()
            .unwrap()
            .max_id_in_partition(PARTITION_ENTITY)
            .unwrap(),
        Some(e)
    );
}

#[test]
fn slices_run_both_ways() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(
        &store,
        &[Attr {
            flags: INDEXED_FLAG,
            ..attr("Test/Size", ValueTag::UInt64)
        }],
    )[0];
    let datoms: Vec<_> = (0..10u64)
        .map(|i| assert(ENTITY_TEMP | (i + 1), a, ValueTag::UInt64, u64v(i * 10)))
        .collect();
    store.transact(&datoms).unwrap();
    let s = store.snapshot().unwrap();
    let low = KeyPrefix::new(
        0,
        a,
        TX_MIN,
        false,
        ValueTag::UInt64,
        IndexType::AvetCurrent,
    );
    let high = KeyPrefix::new(
        u64::MAX,
        a,
        TX_MAX,
        false,
        ValueTag::UInt64,
        IndexType::AvetCurrent,
    );
    let (lk, hk) = (
        Datom::new(low, u64v(20)).to_key(),
        Datom::new(high, u64v(50)).to_key(),
    );
    let forward: Vec<_> = s
        .slice(&lk, &hk, false)
        .unwrap()
        .iter()
        .map(|d| d.value.clone())
        .collect();
    assert_eq!(forward, vec![u64v(20), u64v(30), u64v(40), u64v(50)]);
    let backward: Vec<_> = s
        .slice(&hk, &lk, true)
        .unwrap()
        .iter()
        .map(|d| d.value.clone())
        .collect();
    assert_eq!(backward, vec![u64v(50), u64v(40), u64v(30), u64v(20)]);
}

#[test]
fn as_of_and_history_views() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(
        &store,
        &[Attr {
            flags: INDEXED_FLAG,
            ..attr("Test/Size", ValueTag::UInt64)
        }],
    )[0];
    let r1 = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    let e = r1.remaps[0].1;
    let r2 = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(2))])
        .unwrap();
    let r3 = store
        .transact(&[retract(e, a, ValueTag::UInt64, u64v(2))])
        .unwrap();
    let r4 = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    let s = std::sync::Arc::new(store.snapshot().unwrap());

    let at = |tx: u64| values(&s.entity_as_of(e, tx).unwrap());
    assert_eq!(at(r1.tx_id - 1), vec![]);
    assert_eq!(at(r1.tx_id), vec![(a, u64v(1), false)]);
    assert_eq!(at(r2.tx_id), vec![(a, u64v(2), false)]);
    assert_eq!(at(r3.tx_id), vec![]);
    assert_eq!(at(r4.tx_id), vec![(a, u64v(1), false)]);

    // The AVET index as of the second transaction, both directions.
    let low = Datom::new(
        KeyPrefix::new(
            0,
            a,
            TX_MIN,
            false,
            ValueTag::UInt64,
            IndexType::AvetCurrent,
        ),
        u64v(0),
    )
    .to_key();
    let high = Datom::new(
        KeyPrefix::new(
            u64::MAX,
            a,
            TX_MAX,
            false,
            ValueTag::UInt64,
            IndexType::AvetCurrent,
        ),
        u64v(9),
    )
    .to_key();
    let forward = s.slice_as_of(&low, &high, false, r2.tx_id).unwrap();
    assert_eq!(values(&forward), vec![(a, u64v(2), false)]);
    let backward = s.slice_as_of(&high, &low, true, r2.tx_id).unwrap();
    assert_eq!(values(&backward), vec![(a, u64v(2), false)]);

    // The history view holds every assertion and retraction, in AVET order (value, entity, transaction).
    let all = s.slice_history(&low, &high, false).unwrap();
    assert_eq!(
        values(&all),
        vec![
            (a, u64v(1), false),
            (a, u64v(1), true),
            (a, u64v(1), false),
            (a, u64v(2), false),
            (a, u64v(2), true)
        ]
    );
    assert_eq!(all[2].t(), r4.tx_id);
}

#[test]
fn excise_removes_every_trace_of_an_entity() {
    let store = Store::in_memory(options()).unwrap();
    let ids = declare(
        &store,
        &[
            Attr {
                flags: INDEXED_FLAG,
                ..attr("Test/Size", ValueTag::UInt64)
            },
            attr("Test/Parent", ValueTag::Reference),
            attr(
                "NexusMods.MnemonicDB.Transaction/ExcisedDatoms",
                ValueTag::UInt64,
            ),
        ],
    );
    let (size, parent, excised) = (ids[0], ids[1], ids[2]);
    let r = store
        .transact(&[
            assert(ENTITY_TEMP | 1, size, ValueTag::UInt64, u64v(1)),
            assert(
                ENTITY_TEMP | 2,
                parent,
                ValueTag::Reference,
                u64v(ENTITY_TEMP | 1),
            ),
        ])
        .unwrap();
    let (e, other) = (r.remaps[0].1, r.remaps[1].1);
    store
        .transact(&[assert(e, size, ValueTag::UInt64, u64v(2))])
        .unwrap();
    let x = store.excise(&[e]).unwrap();

    for index in [
        IndexType::EavtCurrent,
        IndexType::EavtHistory,
        IndexType::AevtCurrent,
        IndexType::AevtHistory,
        IndexType::AvetCurrent,
        IndexType::AvetHistory,
        IndexType::TxLog,
    ] {
        assert!(
            of_entity(&store, index, e).is_empty(),
            "{index:?} still has the entity"
        );
    }
    // Other entities keep their datoms, and the transaction records how many current datoms went.
    assert_eq!(of_entity(&store, IndexType::EavtCurrent, other).len(), 1);
    let tx = store.snapshot().unwrap().entity(x.tx_id).unwrap();
    assert!(values(&tx).contains(&(excised, u64v(1), false)));
}

#[test]
fn scan_update_rewrites_keys_in_place() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, &[attr("Test/Size", ValueTag::UInt64)])[0];
    let e = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap()
        .remaps[0]
        .1;
    let tx = store.last_tx();
    let changed = store
        .scan_update(|prefix, value| {
            if prefix.a() == a && value == u64v(1).as_slice() {
                ScanResult::Update(u64v(10))
            } else {
                ScanResult::None
            }
        })
        .unwrap();
    assert!(changed);
    assert_eq!(store.last_tx(), tx);
    assert_eq!(
        values(&of_entity(&store, IndexType::EavtCurrent, e)),
        vec![(a, u64v(10), false)]
    );
    assert_eq!(
        values(&of_entity(&store, IndexType::TxLog, e)),
        vec![(a, u64v(10), false)]
    );
    assert!(!store.scan_update(|_, _| ScanResult::None).unwrap());
}

#[test]
fn migrating_attributes_adds_them_and_changes_their_index() {
    let store = Store::in_memory(options()).unwrap();
    let def = |flags: u8| AttributeDefinition {
        symbol: "Test/Hash".into(),
        tag: ValueTag::UInt64,
        indexed_flags: flags,
        many: false,
        no_history: false,
        optional: true,
    };
    assert!(store.migrate_attributes(&[def(0)]).unwrap().is_some());
    assert!(store.migrate_attributes(&[def(0)]).unwrap().is_none());
    let a = store.attributes().id_of("Test/Hash").unwrap();
    assert!(store.attributes().get(a).optional);
    let e = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap()
        .remaps[0]
        .1;
    store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(2))])
        .unwrap();
    assert!(of_entity(&store, IndexType::AvetCurrent, e).is_empty());

    // Turning the index on copies current and past values into AVET; turning it off removes them again.
    store
        .migrate_attributes(&[def(INDEXED_FLAG)])
        .unwrap()
        .unwrap();
    assert!(store.attributes().get(a).is_indexed());
    assert_eq!(
        values(&of_entity(&store, IndexType::AvetCurrent, e)),
        vec![(a, u64v(2), false)]
    );
    assert_eq!(of_entity(&store, IndexType::AvetHistory, e).len(), 2);
    store.migrate_attributes(&[def(0)]).unwrap().unwrap();
    assert!(of_entity(&store, IndexType::AvetCurrent, e).is_empty());
    assert!(of_entity(&store, IndexType::AvetHistory, e).is_empty());

    // A changed value type needs a written migration.
    let mut changed = def(0);
    changed.tag = ValueTag::Utf8;
    assert!(matches!(
        store.migrate_attributes(&[changed]),
        Err(Error::Invalid(_))
    ));
}
