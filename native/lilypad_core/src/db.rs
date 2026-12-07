//! The C ABI of the datom database (`lilypad_db`), used by the vendored MnemonicDB in .NET
//! (`src/NexusMods.MnemonicDB`, through `NexusMods.Native.Database`).
//!
//! Unlike the rest of this library these calls exchange binary data, because the database is read one datom at a
//! time (see `docs/agents/mnemonicdb-port.md`, "Interop for the database"):
//! - Datoms cross in the .NET `IndexSegment` layout (`lilypad_db::segment`).
//! - A transaction result is `[u64 tx id][u32 count][count × (u64 temporary id, u64 new id)]`, little-endian.
//! - A unique constraint violation returns [`LP_DB_UNIQUE`] with `[u16 attribute][value bytes]`.
//! - Reads go through a cursor ([`lp_cursor_seek`] and friends) that hands out pointers into memory it owns until the
//!   next move.
//!
//! Handles ([`LpDb`], [`LpSnapshot`], [`LpCursor`]) are freed by their `_close`/`_free` function. Snapshots and
//! cursors keep their read view alive on their own; free them before closing the database so that it can compact.

use crate::{guarded_raw as guarded, slice, LpBuffer, LP_ERROR};
use lilypad_db::changes::{changes, Observers};
use lilypad_db::key::{Datom, ValueTag};
use lilypad_db::segment::decode_segment;
use lilypad_db::store::{
    AttributeDefinition, Error, ScanResult, Snapshot, Store, StoreOptions, TxResult,
};
use lilypad_db::view::{ReadCursor, ViewMode};
use std::ffi::c_void;
use std::io::{Read, Write};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::Arc;

/// A unique attribute would hold the same value twice; the output holds `[u16 attribute][value bytes]`.
pub const LP_DB_UNIQUE: i32 = 4;

/// An open database.
pub struct LpDb {
    store: Store,
}

impl LpDb {
    /// The database.
    pub fn store(&self) -> &Store {
        &self.store
    }
}

/// A read view of the database as of one transaction.
pub struct LpSnapshot {
    snapshot: Arc<Snapshot>,
}

/// A read position in a snapshot: in its current datoms, or in its history or as-of view.
pub struct LpCursor {
    cursor: ReadCursor,
    error: Option<String>,
}

/// The datom under a cursor: its stored key (prefix and value, or only the hash of a hashed blob) and the stored
/// value (the rest of a hashed blob, else empty). Valid until the cursor moves or is freed.
#[repr(C)]
pub struct LpDatomView {
    pub key: *const u8,
    pub key_len: usize,
    pub extra: *const u8,
    pub extra_len: usize,
}

/// Returns the current time in .NET ticks (100 ns since 0001-01-01 UTC).
pub type LpClockCallback = extern "C" fn(*mut c_void) -> i64;

/// Decides what happens to one stored datom during a scan update: gets the datom (prefix and value) and returns 0
/// to keep it, 1 to replace it with the datom written to `out`/`out_len` (memory the caller keeps alive until its
/// next call), 2 to delete it, 3 to stop the scan and change nothing (the caller failed).
pub type LpScanCallback =
    extern "C" fn(*mut c_void, *const u8, usize, *mut *const u8, *mut usize) -> u8;

/// Writes `len` bytes; returns 0 on success.
pub type LpWriteCallback = extern "C" fn(*mut c_void, *const u8, usize) -> i32;

/// Reads up to `len` bytes into the buffer; returns the number read, 0 at the end, a negative number on error.
pub type LpReadCallback = extern "C" fn(*mut c_void, *mut u8, usize) -> isize;

type Failure = (i32, Vec<u8>);

fn failure(message: impl ToString) -> Failure {
    (LP_ERROR, message.to_string().into_bytes())
}

fn db_error(e: Error) -> Failure {
    match e {
        Error::UniqueConstraint { attribute, value } => {
            let mut out = attribute.to_le_bytes().to_vec();
            out.extend_from_slice(&value);
            (LP_DB_UNIQUE, out)
        }
        other => failure(other),
    }
}

/// A copy of `count` 16-bit numbers (none for a null pointer).
unsafe fn numbers(p: *const u16, count: usize) -> Vec<u16> {
    if p.is_null() || count == 0 {
        Vec::new()
    } else {
        std::slice::from_raw_parts(p, count).to_vec()
    }
}

fn tx_result(r: &TxResult) -> Vec<u8> {
    let mut out = Vec::with_capacity(12 + r.remaps.len() * 16);
    out.extend_from_slice(&r.tx_id.to_le_bytes());
    out.extend_from_slice(&(r.remaps.len() as u32).to_le_bytes());
    for (temp, real) in &r.remaps {
        out.extend_from_slice(&temp.to_le_bytes());
        out.extend_from_slice(&real.to_le_bytes());
    }
    out
}

/// Opens (or creates) the database file at the UTF-8 `path`, or an in-memory database when `path_len` is 0, and
/// writes its handle to `out_db`. Transactions are written to disk before they return when `durable` is not 0.
/// `clock` (may be null for the system clock) gives each transaction's timestamp.
///
/// # Safety
/// `path` must point to `path_len` readable bytes; `out_db` and `out` must be writable; `clock_context` must stay
/// valid for as long as the database is open.
#[no_mangle]
pub unsafe extern "C" fn lp_db_open(
    path: *const u8,
    path_len: usize,
    durable: u8,
    clock: Option<LpClockCallback>,
    clock_context: *mut c_void,
    out_db: *mut *mut LpDb,
    out: *mut LpBuffer,
) -> i32 {
    let path = slice(path, path_len);
    let context = clock_context as usize;
    let out_db = out_db as usize;
    guarded(out, move || {
        let path = std::str::from_utf8(path).map_err(|e| failure(format!("bad path: {e}")))?;
        let mut options = StoreOptions {
            durable: durable != 0,
            ..StoreOptions::default()
        };
        if let Some(clock) = clock {
            options.clock = Box::new(move || clock(context as *mut c_void));
        }
        let store = if path.is_empty() {
            Store::in_memory(options)
        } else {
            Store::open(std::path::Path::new(path), options)
        }
        .map_err(db_error)?;
        *(out_db as *mut *mut LpDb) = Box::into_raw(Box::new(LpDb { store }));
        Ok(Vec::new())
    })
}

/// Closes a database. With `compact` not 0 it first gives back the space of freed pages, which needs every
/// snapshot and cursor to be freed; if one is still alive, the database closes without compacting and the call
/// returns [`LP_ERROR`] with the reason.
///
/// # Safety
/// `db` must come from [`lp_db_open`], must not be in use by another call, and must not be closed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_db_close(db: *mut LpDb, compact: u8, out: *mut LpBuffer) -> i32 {
    if db.is_null() {
        return crate::LP_OK;
    }
    let mut db = Box::from_raw(db);
    guarded(out, move || {
        if compact != 0 {
            db.store.compact().map_err(db_error)?;
        }
        Ok(Vec::new())
    })
}

/// The id of the last committed transaction.
///
/// # Safety
/// `db` must be an open database.
#[no_mangle]
pub unsafe extern "C" fn lp_db_last_tx(db: *const LpDb) -> u64 {
    let db = &*db;
    db.store.last_tx()
}

/// Takes a read view of the database as of its last transaction and writes its handle to `out_snapshot`.
///
/// # Safety
/// `db` must be an open database; `out_snapshot` and `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_snapshot(
    db: *const LpDb,
    out_snapshot: *mut *mut LpSnapshot,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let out_snapshot = out_snapshot as usize;
    guarded(out, move || {
        let snapshot = Arc::new(db.store.snapshot().map_err(db_error)?);
        *(out_snapshot as *mut *mut LpSnapshot) = Box::into_raw(Box::new(LpSnapshot { snapshot }));
        Ok(Vec::new())
    })
}

/// The transaction a snapshot shows the database as of.
///
/// # Safety
/// `snapshot` must be a live snapshot.
#[no_mangle]
pub unsafe extern "C" fn lp_snapshot_tx(snapshot: *const LpSnapshot) -> u64 {
    let snapshot = &*snapshot;
    snapshot.snapshot.tx_id
}

/// Writes the largest entity id of a partition to `out_id` and returns 1, or returns 0 when the partition is empty.
/// Returns -1 if the database could not be read.
///
/// # Safety
/// `snapshot` must be a live snapshot; `out_id` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_snapshot_max_id(
    snapshot: *const LpSnapshot,
    partition: u8,
    out_id: *mut u64,
) -> i32 {
    let snapshot = &(*snapshot).snapshot;
    match catch_unwind(AssertUnwindSafe(|| snapshot.max_id_in_partition(partition))) {
        Ok(Ok(Some(id))) => {
            *out_id = id;
            1
        }
        Ok(Ok(None)) => 0,
        _ => -1,
    }
}

/// Frees a snapshot.
///
/// # Safety
/// `snapshot` must come from [`lp_db_snapshot`] and must not be freed twice. Cursors made from it stay usable.
#[no_mangle]
pub unsafe extern "C" fn lp_snapshot_free(snapshot: *mut LpSnapshot) {
    if !snapshot.is_null() {
        drop(Box::from_raw(snapshot));
    }
}

/// Creates a cursor on a snapshot. It is not on any datom until it is seeked.
///
/// # Safety
/// `snapshot` must be a live snapshot.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_new(snapshot: *const LpSnapshot) -> *mut LpCursor {
    Box::into_raw(Box::new(LpCursor {
        cursor: ReadCursor::open((*snapshot).snapshot.clone(), None),
        error: None,
    }))
}

/// The history view: every datom, current and past, with the retractions (`mode` of [`lp_cursor_new_view`]).
pub const LP_VIEW_HISTORY: u8 = 0;
/// The as-of view: the database right after transaction `tx` (`mode` of [`lp_cursor_new_view`]).
pub const LP_VIEW_AS_OF: u8 = 1;

/// Opens a cursor on the history ([`LP_VIEW_HISTORY`]) or as-of ([`LP_VIEW_AS_OF`], as of `tx`) view of a
/// snapshot. It moves like a plain cursor, except that it moves forwards after a seek and backwards after a
/// seek to the previous datom; seek keys may be keys of either variant of an index. Free it with
/// [`lp_cursor_free`].
///
/// # Safety
/// `snapshot` must be a live snapshot.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_new_view(
    snapshot: *const LpSnapshot,
    mode: u8,
    tx: u64,
) -> *mut LpCursor {
    let mode = if mode == LP_VIEW_AS_OF {
        ViewMode::AsOf(tx)
    } else {
        ViewMode::History
    };
    Box::into_raw(Box::new(LpCursor {
        cursor: ReadCursor::open((*snapshot).snapshot.clone(), Some(mode)),
        error: None,
    }))
}

unsafe fn cursor_move(
    cursor: *mut LpCursor,
    view: *mut LpDatomView,
    f: impl FnOnce(&mut ReadCursor) -> lilypad_db::store::Result<bool>,
) -> i32 {
    let c = &mut *cursor;
    let result = catch_unwind(AssertUnwindSafe(|| f(&mut c.cursor)));
    let on_datom = match result {
        Ok(Ok(on)) => on,
        Ok(Err(e)) => {
            c.error = Some(e.to_string());
            return -1;
        }
        Err(_) => {
            c.error = Some("native code panicked while reading the database".into());
            return -1;
        }
    };
    if let Some(view) = view.as_mut() {
        if on_datom {
            let (key, extra) = (c.cursor.key(), c.cursor.extra());
            *view = LpDatomView {
                key: key.as_ptr(),
                key_len: key.len(),
                extra: extra.as_ptr(),
                extra_len: extra.len(),
            };
        } else {
            *view = LpDatomView {
                key: std::ptr::null(),
                key_len: 0,
                extra: std::ptr::null(),
                extra_len: 0,
            };
        }
    }
    on_datom as i32
}

/// Moves to the first datom at or after `key`. Returns 1 and fills `view` when on a datom, 0 past the end, -1 on
/// a read error ([`lp_cursor_error`] says why).
///
/// # Safety
/// `cursor` must be a live cursor used by one thread at a time; `key` must point to `key_len` bytes; `view` must
/// be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_seek(
    cursor: *mut LpCursor,
    key: *const u8,
    key_len: usize,
    view: *mut LpDatomView,
) -> i32 {
    let key = slice(key, key_len);
    cursor_move(cursor, view, |c| c.seek(key))
}

/// Moves to the last datom before `key`. Returns like [`lp_cursor_seek`].
///
/// # Safety
/// As for [`lp_cursor_seek`].
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_seek_prev(
    cursor: *mut LpCursor,
    key: *const u8,
    key_len: usize,
    view: *mut LpDatomView,
) -> i32 {
    let key = slice(key, key_len);
    cursor_move(cursor, view, |c| c.seek_prev(key))
}

/// Moves to the next datom. Returns like [`lp_cursor_seek`].
///
/// # Safety
/// `cursor` must be a live cursor used by one thread at a time; `view` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_next(cursor: *mut LpCursor, view: *mut LpDatomView) -> i32 {
    cursor_move(cursor, view, |c| c.move_next())
}

/// Moves to the previous datom. Returns like [`lp_cursor_seek`].
///
/// # Safety
/// As for [`lp_cursor_next`].
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_prev(cursor: *mut LpCursor, view: *mut LpDatomView) -> i32 {
    cursor_move(cursor, view, |c| c.move_prev())
}

/// Fills `view` with the datom under the cursor and returns 1, or returns 0 when the cursor is not on a datom.
///
/// # Safety
/// `cursor` must be a live cursor; `view` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_current(cursor: *const LpCursor, view: *mut LpDatomView) -> i32 {
    let c = &(&*cursor).cursor;
    if !c.valid() {
        return 0;
    }
    let (key, extra) = (c.key(), c.extra());
    *view = LpDatomView {
        key: key.as_ptr(),
        key_len: key.len(),
        extra: extra.as_ptr(),
        extra_len: extra.len(),
    };
    1
}

/// Writes the message of the cursor's last read error to `out` (empty if there was none).
///
/// # Safety
/// `cursor` must be a live cursor; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_error(cursor: *const LpCursor, out: *mut LpBuffer) -> i32 {
    let message = (*cursor).error.clone().unwrap_or_default();
    guarded(out, move || Ok(message.into_bytes()))
}

/// Frees a cursor.
///
/// # Safety
/// `cursor` must come from [`lp_cursor_new`] and must not be freed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_cursor_free(cursor: *mut LpCursor) {
    if !cursor.is_null() {
        drop(Box::from_raw(cursor));
    }
}

/// Commits a transaction of `count` datoms in the .NET `IndexSegment` layout. Entity ids in the temporary
/// partition become new ids. The output is the transaction result (see the module documentation).
///
/// # Safety
/// `db` must be an open database; `segment` must point to `segment_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_transact(
    db: *const LpDb,
    segment: *const u8,
    segment_len: usize,
    count: u32,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let segment = slice(segment, segment_len);
    guarded(out, move || {
        let datoms = decode_segment(count as usize, segment).map_err(db_error)?;
        let result = db.store.transact(&datoms).map_err(db_error)?;
        Ok(tx_result(&result))
    })
}

/// The schema version and which of the `count` `known` migration numbers are due. The output is
/// `[u16 current][u8 newer][u32 n][u16 pending...]`; `newer` is 1 when the database was made by an app that knows
/// later migrations than every one in `known`.
///
/// # Safety
/// `db` must be an open database; `known` must point to `count` numbers; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_migration_plan(
    db: *const LpDb,
    known: *const u16,
    count: usize,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let known = numbers(known, count);
    guarded(out, move || {
        let plan = db.store.migration_plan(&known).map_err(db_error)?;
        let mut bytes = Vec::with_capacity(7 + plan.pending.len() * 2);
        bytes.extend_from_slice(&plan.current.to_le_bytes());
        bytes.push(plan.newer as u8);
        bytes.extend_from_slice(&(plan.pending.len() as u32).to_le_bytes());
        for m in &plan.pending {
            bytes.extend_from_slice(&m.to_le_bytes());
        }
        Ok(bytes)
    })
}

/// Sets up a new database at the newest of the `known` migrations, logging each as not run. Refused for a database
/// that has a schema version. The output is the transaction result.
///
/// # Safety
/// `db` must be an open database; `known` must point to `count` numbers; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_initial_schema(
    db: *const LpDb,
    known: *const u16,
    count: usize,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let known = numbers(known, count);
    guarded(out, move || {
        let result = db.store.initial_schema(&known).map_err(db_error)?;
        Ok(tx_result(&result))
    })
}

/// Commits the changes of migration `migration` (`count` datoms in the `IndexSegment` layout, possibly none) with
/// its log item and the new schema version, in one transaction. Refused unless `migration` is newer than the
/// database's version. The output is the transaction result.
///
/// # Safety
/// `db` must be an open database; `segment` must point to `segment_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_transact_migration(
    db: *const LpDb,
    segment: *const u8,
    segment_len: usize,
    count: u32,
    migration: u16,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let segment = slice(segment, segment_len);
    guarded(out, move || {
        let datoms = decode_segment(count as usize, segment).map_err(db_error)?;
        let result = db
            .store
            .transact_migration(&datoms, migration)
            .map_err(db_error)?;
        Ok(tx_result(&result))
    })
}

/// Removes entities and every trace of them, history and transaction log included (`Excise`). The output is the
/// transaction result.
///
/// # Safety
/// `db` must be an open database; `ids` must point to `count` entity ids; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_excise(
    db: *const LpDb,
    ids: *const u64,
    count: usize,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let ids: Vec<u64> = if ids.is_null() || count == 0 {
        Vec::new()
    } else {
        std::slice::from_raw_parts(ids, count).to_vec()
    };
    guarded(out, move || {
        let result = db.store.excise(&ids).map_err(db_error)?;
        Ok(tx_result(&result))
    })
}

fn read_definitions(mut data: &[u8]) -> Result<Vec<AttributeDefinition>, Failure> {
    let bad = || failure("bad attribute definitions");
    let mut out = Vec::new();
    while !data.is_empty() {
        if data.len() < 2 {
            return Err(bad());
        }
        let len = u16::from_le_bytes([data[0], data[1]]) as usize;
        if data.len() < 2 + len + 5 {
            return Err(bad());
        }
        let symbol = std::str::from_utf8(&data[2..2 + len])
            .map_err(|_| bad())?
            .to_string();
        let rest = &data[2 + len..];
        let tag = ValueTag::from_u8(rest[0]).ok_or_else(bad)?;
        out.push(AttributeDefinition {
            symbol,
            tag,
            indexed_flags: rest[1],
            many: rest[2] != 0,
            no_history: rest[3] != 0,
            optional: rest[4] != 0,
        });
        data = &rest[5..];
    }
    Ok(out)
}

/// Brings the stored attribute definitions in line with the declared ones (`SimpleMigration`). `definitions` is a
/// list of `[u16 symbol length][UTF-8 Namespace/Name][u8 value tag][u8 indexed flags][u8 many][u8 no history]
/// [u8 optional]`. The output is `[u8 0]` when nothing changed, else `[u8 1]` and the transaction result.
///
/// # Safety
/// `db` must be an open database; `definitions` must point to `len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_migrate(
    db: *const LpDb,
    definitions: *const u8,
    len: usize,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let definitions = slice(definitions, len);
    guarded(out, move || {
        let definitions = read_definitions(definitions)?;
        match db
            .store
            .migrate_attributes(&definitions)
            .map_err(db_error)?
        {
            None => Ok(vec![0]),
            Some(result) => {
                let mut out = vec![1];
                out.extend(tx_result(&result));
                Ok(out)
            }
        }
    })
}

/// Rewrites or deletes stored datoms in place, without a new transaction (`ScanUpdate`): `callback` sees every
/// datom of every index. The output is `[u8 1]` if anything changed, else `[u8 0]`.
///
/// # Safety
/// `db` must be an open database; `callback` must follow [`LpScanCallback`]; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_scan_update(
    db: *const LpDb,
    callback: LpScanCallback,
    context: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let context = context as usize;
    guarded(out, move || {
        let mut key = Vec::new();
        let changed = db
            .store
            .scan_update(|prefix, value| {
                key.clear();
                key.extend_from_slice(&prefix.to_bytes());
                key.extend_from_slice(value);
                let mut new_ptr: *const u8 = std::ptr::null();
                let mut new_len = 0usize;
                match callback(
                    context as *mut c_void,
                    key.as_ptr(),
                    key.len(),
                    &mut new_ptr,
                    &mut new_len,
                ) {
                    1 => {
                        let new = Datom::from_key(slice(new_ptr, new_len));
                        *prefix = new.prefix;
                        ScanResult::Update(new.value)
                    }
                    2 => ScanResult::Delete,
                    3 => ScanResult::Abort,
                    _ => ScanResult::None,
                }
            })
            .map_err(db_error)?;
        Ok(vec![changed as u8])
    })
}

struct CallbackWriter {
    callback: LpWriteCallback,
    context: usize,
}

impl Write for CallbackWriter {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        match (self.callback)(self.context as *mut c_void, buf.as_ptr(), buf.len()) {
            0 => Ok(buf.len()),
            _ => Err(std::io::Error::other("the export stream failed")),
        }
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

struct CallbackReader {
    callback: LpReadCallback,
    context: usize,
}

impl Read for CallbackReader {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        match (self.callback)(self.context as *mut c_void, buf.as_mut_ptr(), buf.len()) {
            n if n >= 0 => Ok(n as usize),
            _ => Err(std::io::Error::other("the import stream failed")),
        }
    }
}

/// Writes the whole database in MnemonicDB's export format (`MDBX` version 1) through `callback`. The output is
/// the number of datoms written (`u64`).
///
/// # Safety
/// `db` must be an open database; `callback` must follow [`LpWriteCallback`]; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_export(
    db: *const LpDb,
    callback: LpWriteCallback,
    context: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let mut writer = std::io::BufWriter::with_capacity(
        1 << 20,
        CallbackWriter {
            callback,
            context: context as usize,
        },
    );
    guarded(out, move || {
        let count = db.store.export(&mut writer).map_err(db_error)?;
        writer.flush().map_err(failure)?;
        Ok(count.to_le_bytes().to_vec())
    })
}

/// Replaces the whole database with an export read through `callback`. The output is the number of datoms read
/// (`u64`).
///
/// # Safety
/// `db` must be an open database; `callback` must follow [`LpReadCallback`]; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_db_import(
    db: *const LpDb,
    callback: LpReadCallback,
    context: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let db = &*db;
    let mut reader = std::io::BufReader::with_capacity(
        1 << 20,
        CallbackReader {
            callback,
            context: context as usize,
        },
    );
    guarded(out, move || {
        let count = db.store.import(&mut reader).map_err(db_error)?;
        Ok(count.to_le_bytes().to_vec())
    })
}

/// The observers of one connection's change feed (`lilypad_db::changes`).
pub struct LpObservers {
    observers: Observers,
}

/// Makes an empty set of observers. Free it with [`lp_observers_free`].
#[no_mangle]
pub extern "C" fn lp_observers_new() -> *mut LpObservers {
    Box::into_raw(Box::new(LpObservers {
        observers: Observers::new(),
    }))
}

/// Watches the keys between `from` and `to` (both included, in either order) under `id`.
///
/// # Safety
/// `observers` must be live and used by one thread at a time; `from` and `to` must point to their lengths in bytes.
#[no_mangle]
pub unsafe extern "C" fn lp_observers_add(
    observers: *mut LpObservers,
    id: u64,
    from: *const u8,
    from_len: usize,
    to: *const u8,
    to_len: usize,
) {
    let (from, to) = (slice(from, from_len), slice(to, to_len));
    (*observers).observers.add(id, from, to);
}

/// Stops watching for `id`.
///
/// # Safety
/// `observers` must be live and used by one thread at a time.
#[no_mangle]
pub unsafe extern "C" fn lp_observers_remove(observers: *mut LpObservers, id: u64) {
    (*observers).observers.remove(id);
}

/// Frees a set of observers.
///
/// # Safety
/// `observers` must come from [`lp_observers_new`] and must not be freed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_observers_free(observers: *mut LpObservers) {
    if !observers.is_null() {
        drop(Box::from_raw(observers));
    }
}

/// The changes transaction `tx` made (read from `snapshot`'s transaction log) and the observers they reach.
/// Output, little-endian: `[u32 changes]` then per change `[u8 kind (0 add, 1 remove, 2 update)][u32 datom][u32
/// previous datom, or u32::MAX]`, positions in the transaction's datoms in log order; then `[u32 observers]` and
/// per observer `[u64 id][u32 count][count × u32 change position]`.
///
/// # Safety
/// `observers` must be live and used by one thread at a time; `db` must be open; `snapshot` must be live; `out`
/// must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_observers_changes(
    observers: *const LpObservers,
    db: *const LpDb,
    snapshot: *const LpSnapshot,
    tx: u64,
    out: *mut LpBuffer,
) -> i32 {
    let observers = &(*observers).observers;
    let db = &*db;
    let snapshot = &(*snapshot).snapshot;
    guarded(out, move || {
        let datoms = snapshot.transaction(tx).map_err(failure)?;
        let changes = changes(&datoms, &db.store.attributes());
        let matches = observers.matches(&datoms, &changes);
        let mut bytes = Vec::with_capacity(8 + changes.len() * 9);
        bytes.extend_from_slice(&(changes.len() as u32).to_le_bytes());
        for c in &changes {
            bytes.push(c.kind as u8);
            bytes.extend_from_slice(&(c.datom as u32).to_le_bytes());
            bytes.extend_from_slice(&c.previous.map_or(u32::MAX, |p| p as u32).to_le_bytes());
        }
        bytes.extend_from_slice(&(matches.len() as u32).to_le_bytes());
        for (id, hits) in &matches {
            bytes.extend_from_slice(&id.to_le_bytes());
            bytes.extend_from_slice(&(hits.len() as u32).to_le_bytes());
            for h in hits {
                bytes.extend_from_slice(&(*h as u32).to_le_bytes());
            }
        }
        Ok(bytes)
    })
}
