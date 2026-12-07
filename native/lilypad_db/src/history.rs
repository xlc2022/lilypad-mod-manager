//! Whole slices of the history and as-of views (see [`crate::view`], which does the reading).

use crate::compare::compare_in_index;
use crate::key::{Datom, KeyPrefix};
use crate::store::{Result, Snapshot};
use crate::view::{ViewCursor, ViewMode};
use std::cmp::Ordering;
use std::sync::Arc;

impl Snapshot {
    fn view_slice(
        self: &Arc<Self>,
        mode: ViewMode,
        from: &[u8],
        to: &[u8],
        reverse: bool,
    ) -> Result<Vec<Datom>> {
        let (low, high) = if reverse { (to, from) } else { (from, to) };
        let index = KeyPrefix::read(low).index().current_variant();
        let mut cursor = ViewCursor::new(self.clone(), mode);
        let mut out = Vec::new();
        let mut on = cursor.seek(low)?;
        while on && compare_in_index(index, cursor.key(), high) != Ordering::Greater {
            out.push(Datom::from_entry(cursor.key(), cursor.extra()));
            on = cursor.move_next()?;
        }
        // The views give the same datoms in both directions, so a reverse slice is the forward one reversed.
        if reverse {
            out.reverse();
        }
        Ok(out)
    }

    /// Every datom the slice has ever held, current and past, with the retractions (`HistorySnapshot`). `from`
    /// and `to` are keys of the current or the history variant of an index, both included; with `reverse`,
    /// `from` is the larger.
    pub fn slice_history(
        self: &Arc<Self>,
        from: &[u8],
        to: &[u8],
        reverse: bool,
    ) -> Result<Vec<Datom>> {
        self.view_slice(ViewMode::History, from, to, reverse)
    }

    /// The slice as it was right after transaction `tx` (`AsOfSnapshot`).
    pub fn slice_as_of(
        self: &Arc<Self>,
        from: &[u8],
        to: &[u8],
        reverse: bool,
        tx: u64,
    ) -> Result<Vec<Datom>> {
        self.view_slice(ViewMode::AsOf(tx), from, to, reverse)
    }

    /// The datoms of an entity as they were right after transaction `tx`.
    pub fn entity_as_of(self: &Arc<Self>, e: u64, tx: u64) -> Result<Vec<Datom>> {
        use crate::key::{IndexType, ValueTag, TX_MAX, TX_MIN};
        let from =
            KeyPrefix::new(e, 0, TX_MIN, false, ValueTag::Null, IndexType::EavtCurrent).to_bytes();
        let mut to = KeyPrefix::new(
            e,
            u16::MAX,
            TX_MAX,
            true,
            ValueTag::Tuple2UShortUtf8I,
            IndexType::EavtCurrent,
        )
        .to_bytes()
        .to_vec();
        to.extend_from_slice(&[0xFF; 64]);
        Ok(self
            .slice_as_of(&from, &to, false, tx)?
            .into_iter()
            .filter(|d| d.e() == e)
            .collect())
    }
}
