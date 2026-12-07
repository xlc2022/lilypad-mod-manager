//! Benchmark of the datom store on a Cyberpunk-sized loadout:
//! `cargo run --release --example bench -- [mods] [files_per_mod] [--no-sync]` (default 2000 mods x 75 files =
//! 150,000 files; `--no-sync` commits without waiting for the disk, like MnemonicDB's RocksDB setup).
//!
//! Each file is an entity with 7 attributes, shaped like the app's loadout files: a unique-ish indexed path tuple,
//! an indexed hash, a size, a reference to its mod, a reference to the loadout, a name and a flag.

use lilypad_db::attrs::*;
use lilypad_db::key::*;
use lilypad_db::store::*;
use std::time::Instant;

const ENTITY_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ENTITY as u64) << 40;
const ATTRIBUTE_TEMP: u64 = (PARTITION_TEMP as u64) << 56 | (PARTITION_ATTRIBUTE as u64) << 40;

fn declare(store: &Store, attrs: &[(&str, ValueTag, u8)]) -> Vec<u16> {
    let mut datoms = Vec::new();
    for (i, (symbol, tag, flags)) in attrs.iter().enumerate() {
        let e = ATTRIBUTE_TEMP | (i as u64 + 1);
        datoms.push(assert(
            e,
            ATTR_UNIQUE_ID,
            ValueTag::Ascii,
            symbol.as_bytes().to_vec(),
        ));
        datoms.push(assert(
            e,
            ATTR_VALUE_TYPE,
            ValueTag::UInt8,
            vec![*tag as u8],
        ));
        datoms.push(assert(
            e,
            ATTR_CARDINALITY,
            ValueTag::UInt8,
            vec![CARDINALITY_ONE],
        ));
        datoms.push(assert(e, ATTR_INDEXED, ValueTag::UInt8, vec![*flags]));
    }
    store.transact(&datoms).unwrap();
    let cache = store.attributes();
    attrs.iter().map(|a| cache.id_of(a.0).unwrap()).collect()
}

fn main() {
    let args: Vec<u64> = std::env::args()
        .skip(1)
        .filter_map(|a| a.parse().ok())
        .collect();
    let mods = *args.first().unwrap_or(&2000);
    let files_per_mod = *args.get(1).unwrap_or(&75);
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("bench.db");
    let durable = !std::env::args().any(|a| a == "--no-sync");
    let store = Store::open(
        &path,
        StoreOptions {
            durable,
            ..StoreOptions::default()
        },
    )
    .unwrap();
    println!("durable commits: {durable}");
    let ids = declare(
        &store,
        &[
            ("Bench/Path", ValueTag::Tuple3RefUShortUtf8I, INDEXED_FLAG),
            ("Bench/Hash", ValueTag::UInt64, INDEXED_FLAG),
            ("Bench/Size", ValueTag::UInt64, 0),
            ("Bench/Mod", ValueTag::Reference, 0),
            ("Bench/Loadout", ValueTag::Reference, 0),
            ("Bench/Name", ValueTag::Utf8, 0),
            ("Bench/Enabled", ValueTag::UInt8, 0),
        ],
    );
    let (a_path, a_hash, a_size, a_mod, a_loadout, a_name, a_enabled) =
        (ids[0], ids[1], ids[2], ids[3], ids[4], ids[5], ids[6]);
    let loadout = store
        .transact(&[assert(
            ENTITY_TEMP | 1,
            a_name,
            ValueTag::Utf8,
            b"Loadout".to_vec(),
        )])
        .unwrap()
        .remaps[0]
        .1;

    // 1. One transaction per mod, as installing a collection does.
    let start = Instant::now();
    let mut mod_ids = Vec::new();
    let mut file_ids = Vec::new();
    for m in 0..mods {
        let mod_temp = ENTITY_TEMP | 1;
        let mut datoms = vec![
            assert(
                mod_temp,
                a_name,
                ValueTag::Utf8,
                format!("Mod {m}").into_bytes(),
            ),
            assert(
                mod_temp,
                a_loadout,
                ValueTag::Reference,
                loadout.to_le_bytes().to_vec(),
            ),
            assert(mod_temp, a_enabled, ValueTag::UInt8, vec![1]),
        ];
        for f in 0..files_per_mod {
            let e = ENTITY_TEMP | (f + 2);
            let mut p = loadout.to_le_bytes().to_vec();
            p.extend_from_slice(&1u16.to_le_bytes());
            p.extend_from_slice(
                format!("archive/pc/mod/Mod_{m:05}/File_{f:04}.archive").as_bytes(),
            );
            datoms.push(assert(e, a_path, ValueTag::Tuple3RefUShortUtf8I, p));
            datoms.push(assert(
                e,
                a_hash,
                ValueTag::UInt64,
                (m * 1_000_003 + f).to_le_bytes().to_vec(),
            ));
            datoms.push(assert(
                e,
                a_size,
                ValueTag::UInt64,
                (f * 4096).to_le_bytes().to_vec(),
            ));
            datoms.push(assert(
                e,
                a_mod,
                ValueTag::Reference,
                mod_temp.to_le_bytes().to_vec(),
            ));
            datoms.push(assert(
                e,
                a_loadout,
                ValueTag::Reference,
                loadout.to_le_bytes().to_vec(),
            ));
            datoms.push(assert(
                e,
                a_name,
                ValueTag::Utf8,
                format!("File_{f:04}.archive").into_bytes(),
            ));
            datoms.push(assert(e, a_enabled, ValueTag::UInt8, vec![1]));
        }
        let r = store.transact(&datoms).unwrap();
        for (from, to) in r.remaps {
            if from == mod_temp {
                mod_ids.push(to);
            } else {
                file_ids.push(to);
            }
        }
    }
    let install = start.elapsed();
    let files = mods * files_per_mod;
    let datoms = files * 7 + mods * 3;
    println!(
        "install: {mods} transactions, {files} files, {datoms} datoms in {:.2?} ({:.1} ms per transaction, {:.0} datoms/s)",
        install,
        install.as_secs_f64() * 1000.0 / mods as f64,
        datoms as f64 / install.as_secs_f64()
    );

    // 2. Read every file of the loadout back: back-references to the loadout (VAET), then each entity (EAVT).
    let start = Instant::now();
    let snap = store.snapshot().unwrap();
    let from = Datom::new(
        KeyPrefix::new(
            0,
            a_loadout,
            TX_MIN,
            false,
            ValueTag::Reference,
            IndexType::VaetCurrent,
        ),
        loadout.to_le_bytes().to_vec(),
    );
    let to = Datom::new(
        KeyPrefix::new(
            u64::MAX,
            a_loadout,
            TX_MAX,
            false,
            ValueTag::Reference,
            IndexType::VaetCurrent,
        ),
        loadout.to_le_bytes().to_vec(),
    );
    let refs = snap.slice(&from.to_key(), &to.to_key(), false).unwrap();
    let mut total = 0;
    for d in &refs {
        total += snap.entity(d.e()).unwrap().len();
    }
    let read_all = start.elapsed();
    println!(
        "read loadout: {} entities, {total} datoms in {:.2?}",
        refs.len(),
        read_all
    );

    // 3. Look up 10,000 files by hash (AVET).
    let start = Instant::now();
    let mut found = 0;
    for i in 0..10_000u64 {
        let (m, f) = (i % mods, i % files_per_mod);
        let h = (m * 1_000_003 + f).to_le_bytes().to_vec();
        let from = Datom::new(
            KeyPrefix::new(
                0,
                a_hash,
                TX_MIN,
                false,
                ValueTag::UInt64,
                IndexType::AvetCurrent,
            ),
            h.clone(),
        );
        let to = Datom::new(
            KeyPrefix::new(
                u64::MAX,
                a_hash,
                TX_MAX,
                false,
                ValueTag::UInt64,
                IndexType::AvetCurrent,
            ),
            h,
        );
        found += snap
            .slice(&from.to_key(), &to.to_key(), false)
            .unwrap()
            .len();
    }
    println!(
        "10,000 hash lookups: {found} found in {:.2?}",
        start.elapsed()
    );
    drop(snap);

    // 4. Disable one mod and all its files (a small edit in the UI).
    let start = Instant::now();
    let mut edit = vec![assert(mod_ids[0], a_enabled, ValueTag::UInt8, vec![0])];
    for e in file_ids.iter().take(files_per_mod as usize) {
        edit.push(assert(*e, a_enabled, ValueTag::UInt8, vec![0]));
    }
    store.transact(&edit).unwrap();
    println!(
        "toggle one mod ({} datoms replaced): {:.2?}",
        edit.len(),
        start.elapsed()
    );

    // 5. One big transaction (an import of a whole setup).
    let start = Instant::now();
    let mut big = Vec::new();
    for i in 0..(files as u64) {
        let e = ENTITY_TEMP | (i + 1);
        big.push(assert(
            e,
            a_hash,
            ValueTag::UInt64,
            (i + 7_000_000_000).to_le_bytes().to_vec(),
        ));
        big.push(assert(
            e,
            a_size,
            ValueTag::UInt64,
            i.to_le_bytes().to_vec(),
        ));
        big.push(assert(
            e,
            a_loadout,
            ValueTag::Reference,
            loadout.to_le_bytes().to_vec(),
        ));
    }
    store.transact(&big).unwrap();
    println!(
        "one transaction of {} datoms: {:.2?}",
        big.len(),
        start.elapsed()
    );

    drop(store);
    let size = std::fs::metadata(&path).unwrap().len();
    println!("file size: {:.1} MB", size as f64 / 1e6);
    let start = Instant::now();
    let mut store = Store::open(&path, StoreOptions::default()).unwrap();
    store.compact().unwrap();
    drop(store);
    println!("compact: {:.2?}", start.elapsed());
    let size = std::fs::metadata(&path).unwrap().len();
    println!("file size: {:.1} MB", size as f64 / 1e6);
    let start = Instant::now();
    let store = Store::open(&path, StoreOptions::default()).unwrap();
    println!(
        "reopen: {:.2?} (last tx {:#x})",
        start.elapsed(),
        store.last_tx()
    );
}
