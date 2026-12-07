//! A movable read position in a snapshot, with the four moves MnemonicDB's slice descriptors make on a RocksDB
//! iterator (`ILowLevelIterator`): seek to the first key at or after a key, seek to the last key before a key, next
//! and previous. The .NET side drives it one datom at a time, as it drove RocksDB.

use crate::store::{GlobalKey, Result, Snapshot};
use redb::{ReadOnlyTable, ReadableTable};
use std::ops::Bound;
use std::sync::Arc;

type TableCursor = redb::Cursor<'static, GlobalKey, &'static [u8]>;

/// A read position in a [`Snapshot`]. Each move copies the key and the stored value of the datom it lands on, so
/// [`Cursor::key`] and [`Cursor::extra`] stay valid until the next move.
pub struct Cursor {
    // Declared before `snapshot` so that it is dropped first: it borrows the snapshot's table.
    inner: Option<TableCursor>,
    /// The redb cursor sits in the gap after the current entry (the last move went forward).
    gap_after_current: bool,
    valid: bool,
    key: Vec<u8>,
    extra: Vec<u8>,
    snapshot: Arc<Snapshot>,
}

impl Cursor {
    pub fn new(snapshot: Arc<Snapshot>) -> Cursor {
        Cursor {
            inner: None,
            gap_after_current: true,
            valid: false,
            key: Vec::new(),
            extra: Vec::new(),
            snapshot,
        }
    }

    /// The snapshot this cursor reads.
    pub fn snapshot(&self) -> &Arc<Snapshot> {
        &self.snapshot
    }

    fn table_cursor(&self, key: &[u8]) -> Result<TableCursor> {
        // SAFETY: the table lives inside the `Arc<Snapshot>` this cursor holds, so it does not move and outlives the
        // redb cursor, which is dropped first (field order) or replaced before the snapshot can go away.
        let table: &'static ReadOnlyTable<GlobalKey, &'static [u8]> =
            unsafe { &*(&self.snapshot.table as *const _) };
        Ok(table.lower_bound(Bound::Included(key))?)
    }

    fn land(
        &mut self,
        entry: Option<(
            redb::AccessGuard<'static, GlobalKey>,
            redb::AccessGuard<'static, &'static [u8]>,
        )>,
    ) -> bool {
        match entry {
            Some((k, v)) => {
                self.key.clear();
                self.key.extend_from_slice(k.value());
                self.extra.clear();
                self.extra.extend_from_slice(v.value());
                self.valid = true;
            }
            None => self.valid = false,
        }
        self.valid
    }

    /// Moves to the first key at or after `key` (RocksDB `Seek`).
    pub fn seek(&mut self, key: &[u8]) -> Result<bool> {
        let mut inner = self.table_cursor(key)?;
        let entry = inner.next()?;
        self.inner = Some(inner);
        self.gap_after_current = true;
        Ok(self.land(entry))
    }

    /// Moves to the last key before `key` (RocksDB `Seek`, then `Prev`, or `SeekToLast` past the end).
    pub fn seek_prev(&mut self, key: &[u8]) -> Result<bool> {
        let mut inner = self.table_cursor(key)?;
        let entry = inner.prev()?;
        self.inner = Some(inner);
        self.gap_after_current = false;
        Ok(self.land(entry))
    }

    /// Moves to the next key. Does nothing when the cursor is not on a key.
    pub fn move_next(&mut self) -> Result<bool> {
        if !self.valid {
            return Ok(false);
        }
        let inner = self.inner.as_mut().expect("a valid cursor has a position");
        if !self.gap_after_current {
            // The gap is before the current entry: step over it first.
            inner.next()?;
        }
        let entry = inner.next()?;
        self.gap_after_current = true;
        Ok(self.land(entry))
    }

    /// Moves to the previous key. Does nothing when the cursor is not on a key.
    pub fn move_prev(&mut self) -> Result<bool> {
        if !self.valid {
            return Ok(false);
        }
        let inner = self.inner.as_mut().expect("a valid cursor has a position");
        if self.gap_after_current {
            inner.prev()?;
        }
        let entry = inner.prev()?;
        self.gap_after_current = false;
        Ok(self.land(entry))
    }

    /// Whether the cursor is on a key.
    pub fn valid(&self) -> bool {
        self.valid
    }

    /// The stored key under the cursor: the prefix and the value, or only the hash of a hashed blob.
    pub fn key(&self) -> &[u8] {
        &self.key
    }

    /// The stored value under the cursor: the rest of a hashed blob, empty for every other value.
    pub fn extra(&self) -> &[u8] {
        &self.extra
    }
}
