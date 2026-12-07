//! View cursors (history and as-of, both directions) and the change feed.

use lilypad_db::changes::{changes, ChangeKind, Observers};
use lilypad_db::key::*;
use lilypad_db::store::*;
use lilypad_db::view::{ViewCursor, ViewMode};
use std::sync::Arc;

const ENTITY_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ENTITY as u64) << 40;
const ATTRIBUTE_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ATTRIBUTE as u64) << 40;

fn options() -> StoreOptions {
    StoreOptions {
        durable: false,
        clock: Box::new(|| 638_000_000_000_000_000),
    }
}

fn declare(store: &Store, symbol: &str, tag: ValueTag, many: bool) -> u16 {
    let e = ATTRIBUTE_TEMP | 1;
    let mut datoms = vec![
        assert(e, 1, ValueTag::Ascii, symbol.as_bytes().to_vec()),
        assert(e, 2, ValueTag::UInt8, vec![tag as u8]),
        assert(e, 6, ValueTag::UInt8, vec![1]),
    ];
    if many {
        datoms.push(assert(e, 5, ValueTag::UInt8, vec![2]));
    }
    store.transact(&datoms).unwrap();
    store.attributes().id_of(symbol).unwrap()
}

fn u64v(v: u64) -> Vec<u8> {
    v.to_le_bytes().to_vec()
}

fn eavt(e: u64) -> Vec<u8> {
    KeyPrefix::new(e, 0, TX_MIN, false, ValueTag::Null, IndexType::EavtCurrent)
        .to_bytes()
        .to_vec()
}

fn eavt_after(e: u64) -> Vec<u8> {
    let mut k = KeyPrefix::new(
        e,
        u16::MAX,
        TX_MAX,
        true,
        ValueTag::Tuple2UShortUtf8I,
        IndexType::EavtCurrent,
    )
    .to_bytes()
    .to_vec();
    k.extend_from_slice(&[0xFF; 32]);
    k
}

/// (value, is retraction) of every datom the cursor passes for entity `e`, moving in its direction.
fn walk(c: &mut ViewCursor, e: u64, mut on: bool, forward: bool) -> Vec<(u64, bool)> {
    let mut out = Vec::new();
    while on && KeyPrefix::read(c.key()).e() == e {
        let p = KeyPrefix::read(c.key());
        let v = u64::from_le_bytes(c.key()[PREFIX_SIZE..PREFIX_SIZE + 8].try_into().unwrap());
        out.push((v, p.is_retract()));
        on = if forward {
            c.move_next().unwrap()
        } else {
            c.move_prev().unwrap()
        };
    }
    out
}

#[test]
fn view_cursors_merge_both_indexes_in_both_directions() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, "Test/Size", ValueTag::UInt64, false);
    let r1 = store
        .transact(&[assert(ENTITY_TEMP | 1, a, ValueTag::UInt64, u64v(1))])
        .unwrap();
    let e = r1.remaps[0].1;
    let r2 = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(2))])
        .unwrap();
    let r3 = store
        .transact(&[assert(e, a, ValueTag::UInt64, u64v(3))])
        .unwrap();
    // Another entity after `e`, so the views must stop at `e`'s end without help.
    store
        .transact(&[assert(ENTITY_TEMP | 2, a, ValueTag::UInt64, u64v(9))])
        .unwrap();
    let s = Arc::new(store.snapshot().unwrap());

    // History, forwards: EAVT order is by value, then transaction.
    let mut c = ViewCursor::new(s.clone(), ViewMode::History);
    let on = c.seek(&eavt(e)).unwrap();
    assert_eq!(
        walk(&mut c, e, on, true),
        vec![(1, false), (1, true), (2, false), (2, true), (3, false)]
    );
    // History, backwards: the same, largest first.
    let on = c.seek_prev(&eavt_after(e)).unwrap();
    assert_eq!(
        walk(&mut c, e, on, false),
        vec![(3, false), (2, true), (2, false), (1, true), (1, false)]
    );

    // As of each transaction, both directions.
    for (tx, expected) in [(r1.tx_id, 1), (r2.tx_id, 2), (r3.tx_id, 3)] {
        let mut c = ViewCursor::new(s.clone(), ViewMode::AsOf(tx));
        let on = c.seek(&eavt(e)).unwrap();
        assert_eq!(walk(&mut c, e, on, true), vec![(expected, false)]);
        let on = c.seek_prev(&eavt_after(e)).unwrap();
        assert_eq!(walk(&mut c, e, on, false), vec![(expected, false)]);
    }

    // A view cursor keeps one direction per seek.
    let mut c = ViewCursor::new(s, ViewMode::History);
    assert!(c.seek(&eavt(e)).unwrap());
    assert!(c.move_prev().is_err());
}

#[test]
fn changes_pair_replacements_and_reach_the_observers_of_their_range() {
    let store = Store::in_memory(options()).unwrap();
    let size = declare(&store, "Test/Size", ValueTag::UInt64, false);
    let tags = declare(&store, "Test/Tags", ValueTag::UInt64, true);
    let r1 = store
        .transact(&[
            assert(ENTITY_TEMP | 1, size, ValueTag::UInt64, u64v(1)),
            assert(ENTITY_TEMP | 2, size, ValueTag::UInt64, u64v(5)),
        ])
        .unwrap();
    let (e1, e2) = (r1.remaps[0].1, r1.remaps[1].1);

    // Replace e1's size, retract e2's, add two tags to e1.
    let r2 = store
        .transact(&[
            assert(e1, size, ValueTag::UInt64, u64v(2)),
            retract(e2, size, ValueTag::UInt64, u64v(5)),
            assert(e1, tags, ValueTag::UInt64, u64v(7)),
            assert(e1, tags, ValueTag::UInt64, u64v(8)),
        ])
        .unwrap();
    let s = store.snapshot().unwrap();
    let datoms = s.transaction(r2.tx_id).unwrap();
    let found = changes(&datoms, &store.attributes());

    let kinds: Vec<(ChangeKind, u64, u16)> = found
        .iter()
        .map(|c| (c.kind, datoms[c.datom].e(), datoms[c.datom].a()))
        .collect();
    // The transaction's own timestamp comes first, as the log orders it.
    let tx_timestamp = (datoms[0].e(), datoms[0].a());
    assert_eq!(
        kinds,
        vec![
            (ChangeKind::Add, tx_timestamp.0, tx_timestamp.1),
            (ChangeKind::Update, e1, size),
            (ChangeKind::Add, e1, tags),
            (ChangeKind::Add, e1, tags),
            (ChangeKind::Remove, e2, size),
        ]
    );
    let update = found[1];
    assert!(!datoms[update.datom].prefix.is_retract());
    assert!(datoms[update.previous.unwrap()].prefix.is_retract());

    // Observers: one on entity e1 (EAVT), one on the size attribute (AEVT, given backwards), one on e2.
    let aevt = |a: u16, e: u64, t: u64| {
        KeyPrefix::new(e, a, t, false, ValueTag::Null, IndexType::AevtCurrent)
            .to_bytes()
            .to_vec()
    };
    let mut observers = Observers::new();
    observers.add(10, &eavt(e1), &eavt_after(e1));
    observers.add(11, &aevt(size, e2 + 1000, TX_MAX), &aevt(size, 0, TX_MIN));
    observers.add(12, &eavt(e2), &eavt_after(e2));
    observers.add(13, &eavt(e2), &eavt_after(e2));
    observers.remove(13);
    let matches = observers.matches(&datoms, &found);
    assert_eq!(
        matches,
        vec![(10, vec![1, 2, 3]), (11, vec![1, 4]), (12, vec![4])]
    );
}
