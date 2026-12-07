//! Cursors over the past: the history view (every datom a slice has ever held, with the retractions) and the
//! as-of view (the slice as it was right after a transaction). They move like [`Cursor`]: the .NET slice
//! descriptors seek and step them and decide when to stop.
//!
//! A view cursor reads one index through two plain cursors, one on its current variant and one on its history
//! variant, and merges them in that index's order, ignoring the index byte (`HistoryRefDatomEnumerator`). Each side
//! stops where its index ends. The as-of view keeps current datoms written up to the transaction, and history
//! datoms written up to it that were not retracted by it (`TimeFilteredEnumerator`,
//! `TimeFilteredRetractionEnumerator`).
//!
//! Differences from 0.28.2, both bug fixes:
//! - Backwards, the merge takes the larger key first. 0.28.2 always took the smaller one, so a reversed history
//!   slice came out of order.
//! - The as-of view pairs each value with its retraction within the run of datoms that share an entity, attribute
//!   and value, read forwards even when the cursor moves backwards. 0.28.2 paired neighbours in the direction of
//!   travel, so backwards a retraction was paired with the wrong datom. On well-formed data (an assertion, then its
//!   retraction, for each past value) this is the same as pairing neighbours forwards.

use crate::compare::compare_in_index;
use crate::cursor::Cursor;
use crate::key::{IndexType, KeyPrefix, PREFIX_SIZE};
use crate::store::{Error, Result, Snapshot};
use std::cmp::Ordering;
use std::collections::VecDeque;
use std::sync::Arc;

/// Which view of the past a [`ViewCursor`] reads.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ViewMode {
    /// Every datom, current and past, with the retractions (`HistorySnapshot`).
    History,
    /// The database right after this transaction (`AsOfSnapshot`).
    AsOf(u64),
}

#[derive(Clone)]
struct Entry {
    key: Vec<u8>,
    extra: Vec<u8>,
}

impl Entry {
    fn prefix(&self) -> KeyPrefix {
        KeyPrefix::read(&self.key)
    }

    fn same_value(&self, other: &Entry) -> bool {
        let (a, b) = (self.prefix(), other.prefix());
        a.e() == b.e()
            && a.a() == b.a()
            && a.tag_raw() == b.tag_raw()
            && self.key[PREFIX_SIZE..] == other.key[PREFIX_SIZE..]
    }
}

#[derive(Clone, Copy)]
enum Filter {
    /// Every datom.
    All,
    /// Datoms written up to the transaction.
    UpTo(u64),
    /// History datoms true at the transaction: written up to it and not retracted by it.
    NotRetracted(u64),
}

/// One side of the merge: a plain cursor on one index, stopping where that index ends.
struct Side {
    cursor: Cursor,
    index: u8,
    filter: Filter,
    forward: bool,
    queue: VecDeque<Entry>,
}

impl Side {
    fn new(snapshot: Arc<Snapshot>, filter: Filter) -> Side {
        Side {
            cursor: Cursor::new(snapshot),
            index: 0,
            filter,
            forward: true,
            queue: VecDeque::new(),
        }
    }

    fn start(&mut self, key: &[u8], index: IndexType, forward: bool) -> Result<()> {
        let prefix = KeyPrefix::read(key).with_index(index).to_bytes();
        let mut key = key.to_vec();
        key[..PREFIX_SIZE].copy_from_slice(&prefix);
        self.index = index as u8;
        self.forward = forward;
        self.queue.clear();
        if forward {
            self.cursor.seek(&key)?;
        } else {
            self.cursor.seek_prev(&key)?;
        }
        Ok(())
    }

    /// The datom under the cursor, if it is in this side's index.
    fn peek_raw(&self) -> Option<Entry> {
        if !self.cursor.valid() || KeyPrefix::read(self.cursor.key()).index_raw() != self.index {
            return None;
        }
        Some(Entry {
            key: self.cursor.key().to_vec(),
            extra: self.cursor.extra().to_vec(),
        })
    }

    /// Takes the datom under the cursor and moves on.
    fn pull_raw(&mut self) -> Result<Option<Entry>> {
        let Some(entry) = self.peek_raw() else {
            return Ok(None);
        };
        if self.forward {
            self.cursor.move_next()?;
        } else {
            self.cursor.move_prev()?;
        }
        Ok(Some(entry))
    }

    /// The next datom of this side that the view keeps, in the direction of travel.
    fn next(&mut self) -> Result<Option<Entry>> {
        match self.filter {
            Filter::All => self.pull_raw(),
            Filter::UpTo(tx) => loop {
                match self.pull_raw()? {
                    Some(e) if e.prefix().t() > tx => continue,
                    other => return Ok(other),
                }
            },
            Filter::NotRetracted(tx) => loop {
                if let Some(e) = self.queue.pop_front() {
                    return Ok(Some(e));
                }
                // Read the run of datoms that share an entity, attribute and value.
                let Some(first) = self.pull_raw()? else {
                    return Ok(None);
                };
                let mut run = vec![first];
                while let Some(next) = self.peek_raw() {
                    if !next.same_value(&run[0]) {
                        break;
                    }
                    run.push(next);
                    self.pull_raw()?;
                }
                if !self.forward {
                    run.reverse();
                }
                let mut kept = not_retracted(run, tx);
                if !self.forward {
                    kept.reverse();
                }
                self.queue.extend(kept);
            },
        }
    }
}

/// Keeps the history datoms (in index order) that were true at `tx`: written up to it, and not retracted by it.
fn not_retracted(run: Vec<Entry>, tx: u64) -> Vec<Entry> {
    let mut out = Vec::new();
    let mut it = run
        .into_iter()
        .filter(|d| d.prefix().t() <= tx || d.prefix().is_retract())
        .peekable();
    while let Some(d) = it.next() {
        if d.prefix().t() > tx {
            continue;
        }
        if let Some(next) = it.peek() {
            if next.prefix().is_retract() {
                let retracted_by_then = next.prefix().t() <= tx;
                it.next();
                if retracted_by_then {
                    continue;
                }
            }
        }
        out.push(d);
    }
    out
}

/// A read position in the history or as-of view of a [`Snapshot`]. Moves copy the datom they land on, so
/// [`ViewCursor::key`] and [`ViewCursor::extra`] stay valid until the next move. After [`ViewCursor::seek`] the
/// cursor moves forwards ([`ViewCursor::move_next`]); after [`ViewCursor::seek_prev`], backwards.
pub struct ViewCursor {
    current: Side,
    history: Side,
    has_history: bool,
    index: IndexType,
    forward: bool,
    heads: [Option<Entry>; 2],
    on: Option<Entry>,
}

impl ViewCursor {
    pub fn new(snapshot: Arc<Snapshot>, mode: ViewMode) -> ViewCursor {
        let (current, history) = match mode {
            ViewMode::History => (Filter::All, Filter::All),
            ViewMode::AsOf(tx) => (Filter::UpTo(tx), Filter::NotRetracted(tx)),
        };
        ViewCursor {
            current: Side::new(snapshot.clone(), current),
            history: Side::new(snapshot, history),
            has_history: false,
            index: IndexType::None,
            forward: true,
            heads: [None, None],
            on: None,
        }
    }

    fn start(&mut self, key: &[u8], forward: bool) -> Result<bool> {
        if key.len() < PREFIX_SIZE {
            return Err(Error::Invalid(
                "a seek key is shorter than a key prefix".into(),
            ));
        }
        let index = KeyPrefix::read(key).index();
        let current_index = index.current_variant();
        let history_index = index.history_variant();
        self.index = current_index;
        self.forward = forward;
        self.has_history = history_index != current_index;
        self.current.start(key, current_index, forward)?;
        self.heads[0] = self.current.next()?;
        self.heads[1] = None;
        if self.has_history {
            self.history.start(key, history_index, forward)?;
            self.heads[1] = self.history.next()?;
        }
        self.land()
    }

    /// Moves to the merged head of the two sides and advances the side it came from.
    fn land(&mut self) -> Result<bool> {
        let side = match (&self.heads[0], &self.heads[1]) {
            (None, None) => {
                self.on = None;
                return Ok(false);
            }
            (Some(_), None) => 0,
            (None, Some(_)) => 1,
            (Some(c), Some(h)) => {
                let order = compare_in_index(self.index, &h.key, &c.key);
                let history_first = if self.forward {
                    order == Ordering::Less
                } else {
                    order == Ordering::Greater
                };
                if history_first {
                    1
                } else {
                    0
                }
            }
        };
        self.on = self.heads[side].take();
        self.heads[side] = if side == 0 {
            self.current.next()?
        } else {
            self.history.next()?
        };
        Ok(true)
    }

    /// Moves to the first datom of the view at or after `key` (a key of the current or the history variant of an
    /// index), and moves forwards from there.
    pub fn seek(&mut self, key: &[u8]) -> Result<bool> {
        self.start(key, true)
    }

    /// Moves to the last datom of the view before `key`, and moves backwards from there.
    pub fn seek_prev(&mut self, key: &[u8]) -> Result<bool> {
        self.start(key, false)
    }

    /// Moves to the next datom. Only after [`ViewCursor::seek`].
    pub fn move_next(&mut self) -> Result<bool> {
        if self.on.is_none() {
            return Ok(false);
        }
        if !self.forward {
            return Err(Error::Invalid(
                "a history cursor moved forwards after seeking backwards".into(),
            ));
        }
        self.land()
    }

    /// Moves to the previous datom. Only after [`ViewCursor::seek_prev`].
    pub fn move_prev(&mut self) -> Result<bool> {
        if self.on.is_none() {
            return Ok(false);
        }
        if self.forward {
            return Err(Error::Invalid(
                "a history cursor moved backwards after seeking forwards".into(),
            ));
        }
        self.land()
    }

    pub fn valid(&self) -> bool {
        self.on.is_some()
    }

    /// The stored key under the cursor, with the index byte of the side it came from.
    pub fn key(&self) -> &[u8] {
        self.on.as_ref().map(|e| e.key.as_slice()).unwrap_or(&[])
    }

    /// The rest of a hashed blob under the cursor, else empty.
    pub fn extra(&self) -> &[u8] {
        self.on.as_ref().map(|e| e.extra.as_slice()).unwrap_or(&[])
    }
}

/// A cursor on the current datoms of a snapshot or on one of its views.
pub enum ReadCursor {
    Current(Cursor),
    View(Box<ViewCursor>),
}

impl ReadCursor {
    /// A cursor on the current datoms, or on the given view.
    pub fn open(snapshot: Arc<Snapshot>, view: Option<ViewMode>) -> ReadCursor {
        match view {
            None => ReadCursor::Current(Cursor::new(snapshot)),
            Some(mode) => ReadCursor::View(Box::new(ViewCursor::new(snapshot, mode))),
        }
    }

    pub fn seek(&mut self, key: &[u8]) -> Result<bool> {
        match self {
            ReadCursor::Current(c) => c.seek(key),
            ReadCursor::View(c) => c.seek(key),
        }
    }

    pub fn seek_prev(&mut self, key: &[u8]) -> Result<bool> {
        match self {
            ReadCursor::Current(c) => c.seek_prev(key),
            ReadCursor::View(c) => c.seek_prev(key),
        }
    }

    pub fn move_next(&mut self) -> Result<bool> {
        match self {
            ReadCursor::Current(c) => c.move_next(),
            ReadCursor::View(c) => c.move_next(),
        }
    }

    pub fn move_prev(&mut self) -> Result<bool> {
        match self {
            ReadCursor::Current(c) => c.move_prev(),
            ReadCursor::View(c) => c.move_prev(),
        }
    }

    pub fn valid(&self) -> bool {
        match self {
            ReadCursor::Current(c) => c.valid(),
            ReadCursor::View(c) => c.valid(),
        }
    }

    pub fn key(&self) -> &[u8] {
        match self {
            ReadCursor::Current(c) => c.key(),
            ReadCursor::View(c) => c.key(),
        }
    }

    pub fn extra(&self) -> &[u8] {
        match self {
            ReadCursor::Current(c) => c.extra(),
            ReadCursor::View(c) => c.extra(),
        }
    }
}
