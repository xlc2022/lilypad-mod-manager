//! The read cursor the .NET side drives, hashed blobs kept outside the key, and the export format.

use lilypad_db::cursor::Cursor;
use lilypad_db::key::*;
use lilypad_db::segment::{decode_segment, encode_segment};
use lilypad_db::store::*;
use std::sync::Arc;

const ENTITY_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ENTITY as u64) << 40;
const ATTRIBUTE_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ATTRIBUTE as u64) << 40;

fn options() -> StoreOptions {
    StoreOptions {
        durable: false,
        clock: Box::new(|| 638_000_000_000_000_000),
    }
}

fn declare(store: &Store, symbol: &str, tag: ValueTag) -> u16 {
    let e = ATTRIBUTE_TEMP | 1;
    store
        .transact(&[
            assert(e, 1, ValueTag::Ascii, symbol.as_bytes().to_vec()),
            assert(e, 2, ValueTag::UInt8, vec![tag as u8]),
            assert(e, 6, ValueTag::UInt8, vec![1]),
        ])
        .unwrap();
    store.attributes().id_of(symbol).unwrap()
}

fn eavt(e: u64) -> Vec<u8> {
    KeyPrefix::new(e, 0, TX_MIN, false, ValueTag::Null, IndexType::EavtCurrent)
        .to_bytes()
        .to_vec()
}

fn entities(store: &Store, a: u16, n: u64) -> Vec<u64> {
    let datoms: Vec<Datom> = (1..=n)
        .map(|i| {
            assert(
                ENTITY_TEMP | i,
                a,
                ValueTag::UInt64,
                i.to_le_bytes().to_vec(),
            )
        })
        .collect();
    let r = store.transact(&datoms).unwrap();
    r.remaps.iter().map(|(_, real)| *real).collect()
}

#[test]
fn cursor_moves_like_a_rocksdb_iterator() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, "Test/Value", ValueTag::UInt64);
    let ids = entities(&store, a, 3);
    let snapshot = Arc::new(store.snapshot().unwrap());
    let mut c = Cursor::new(snapshot.clone());

    // Seek lands on the first key at or after the target.
    assert!(c.seek(&eavt(ids[1])).unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[1]);
    assert!(c.move_next().unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[2]);
    // Changing direction returns to the previous key, not the same one.
    assert!(c.move_prev().unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[1]);
    assert!(c.move_prev().unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[0]);
    assert!(c.move_next().unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[1]);

    // SeekToPrev lands on the last key before the target.
    assert!(c.seek_prev(&eavt(ids[2])).unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[1]);
    assert!(c.move_next().unwrap());
    assert_eq!(KeyPrefix::read(c.key()).e(), ids[2]);

    // Past the end of the whole table, then nothing moves.
    let mut last = Cursor::new(snapshot);
    let mut count = 0;
    if last.seek(&[0u8; 16]).unwrap() {
        count += 1;
        while last.move_next().unwrap() {
            count += 1;
        }
    }
    assert!(count > 3);
    assert!(!last.valid());
    assert!(!last.move_next().unwrap());
}

#[test]
fn hashed_blob_keeps_its_data_outside_the_key() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, "Test/Blob", ValueTag::HashedBlob);
    let mut value = 0xDEAD_BEEF_u64.to_le_bytes().to_vec();
    value.extend(std::iter::repeat_n(7u8, 1000));
    let r = store
        .transact(&[assert(
            ENTITY_TEMP | 1,
            a,
            ValueTag::HashedBlob,
            value.clone(),
        )])
        .unwrap();
    let e = r.remaps[0].1;

    let snapshot = store.snapshot().unwrap();
    assert_eq!(snapshot.entity(e).unwrap()[0].value, value);

    let mut c = Cursor::new(Arc::new(snapshot));
    assert!(c.seek(&eavt(e)).unwrap());
    assert_eq!(c.key().len(), PREFIX_SIZE + 8);
    assert_eq!(&c.key()[PREFIX_SIZE..], &value[..8]);
    assert_eq!(c.extra(), &value[8..]);

    // Replacing it moves the whole blob to history and retracts it cleanly.
    let mut other = 0x1234_u64.to_le_bytes().to_vec();
    other.extend_from_slice(b"short");
    store
        .transact(&[assert(e, a, ValueTag::HashedBlob, other.clone())])
        .unwrap();
    let after = store.snapshot().unwrap();
    let current = after.entity(e).unwrap();
    assert_eq!(current.len(), 1);
    assert_eq!(current[0].value, other);
}

#[test]
fn export_and_import_round_trip() {
    let store = Store::in_memory(options()).unwrap();
    let a = declare(&store, "Test/Value", ValueTag::UInt64);
    let ids = entities(&store, a, 40_000);
    let mut file = Vec::new();
    let exported = store.export(&mut file).unwrap();
    assert!(exported > 40_000 * 3);
    assert_eq!(&file[..4], b"MDBX");

    let copy = Store::in_memory(options()).unwrap();
    // Something to be replaced by the import.
    declare(&copy, "Other/Thing", ValueTag::Utf8);
    let imported = copy.import(&mut &file[..]).unwrap();
    assert_eq!(imported, exported);
    assert_eq!(copy.last_tx(), store.last_tx());
    assert_eq!(copy.attributes().id_of("Test/Value"), Some(a));
    assert_eq!(copy.attributes().id_of("Other/Thing"), None);
    let snapshot = copy.snapshot().unwrap();
    assert_eq!(
        snapshot.entity(ids[39_999]).unwrap()[0].value,
        40_000u64.to_le_bytes()
    );

    // New ids continue after the imported ones.
    let more = entities(&copy, a, 1);
    assert!(more[0] > ids[39_999]);

    let mut again = Vec::new();
    store.export(&mut again).unwrap();
    assert_eq!(again, file);
    assert!(copy.import(&mut &b"NOPE"[..]).is_err());
}

#[test]
fn segments_written_by_dotnet_decode() {
    // Two datoms as `IndexSegmentBuilder.Build` lays them out.
    let d = vec![
        assert(5, 7, ValueTag::Utf8, b"abc".to_vec()),
        assert(6, 7, ValueTag::Utf8, Vec::new()),
    ];
    let bytes = encode_segment(&d);
    let offsets: Vec<i32> = (0..3)
        .map(|i| i32::from_le_bytes(bytes[32 + i * 4..36 + i * 4].try_into().unwrap()))
        .collect();
    assert_eq!(offsets, vec![44, 47, 47]);
    assert_eq!(decode_segment(2, &bytes).unwrap(), d);
}
