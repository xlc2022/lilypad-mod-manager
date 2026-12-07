//! Reading the past: the history view (`HistorySnapshot`) and the as-of view (`AsOfSnapshot`) of a snapshot.
//!
//! Both merge a slice of a current index with the same slice of its history index, in that index's order. The
//! as-of view keeps only what was true at a transaction: current datoms written up to it, and history datoms
//! written up to it that were not retracted by it (`TimeFilteredEnumerator`, `TimeFilteredRetractionEnumerator`).
//!
//! Difference from 0.28.2: a reverse as-of slice is filtered in forward order and then reversed. 0.28.2 filtered
//! it backwards, where a retraction comes before the value it retracts, so retracted values could show up.

use crate::compare::compare_in_index;
use crate::key::{Datom, IndexType, KeyPrefix};
use crate::store::{Result, Snapshot};
use std::cmp::Ordering;

fn with_index(key: &[u8], index: IndexType) -> Vec<u8> {
    let mut out = key.to_vec();
    out[..16].copy_from_slice(&KeyPrefix::read(key).with_index(index).to_bytes());
    out
}

/// Merges two lists sorted in `index` order; on equal keys the current datom comes first.
fn merge(index: IndexType, current: Vec<Datom>, history: Vec<Datom>) -> Vec<Datom> {
    let mut out = Vec::with_capacity(current.len() + history.len());
    let (mut c, mut h) = (
        current.into_iter().peekable(),
        history.into_iter().peekable(),
    );
    loop {
        let take_history = match (c.peek(), h.peek()) {
            (None, None) => break,
            (Some(_), None) => false,
            (None, Some(_)) => true,
            (Some(cd), Some(hd)) => {
                compare_in_index(index, &hd.to_key(), &cd.to_key()) == Ordering::Less
            }
        };
        out.push(if take_history {
            h.next().unwrap()
        } else {
            c.next().unwrap()
        });
    }
    out
}

/// Keeps the history datoms that were true at `tx`: written up to it, and not retracted by it.
fn filter_retracted(history: Vec<Datom>, tx: u64) -> Vec<Datom> {
    let mut out = Vec::new();
    let mut it = history
        .into_iter()
        .filter(|d| d.t() <= tx || d.prefix.is_retract())
        .peekable();
    while let Some(d) = it.next() {
        if d.t() > tx {
            continue;
        }
        if let Some(next) = it.peek() {
            if next.prefix.is_retract() {
                let retracted_by_then = next.t() <= tx;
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

impl Snapshot {
    fn both_sides(&self, from: &[u8], to: &[u8]) -> Result<(IndexType, Vec<Datom>, Vec<Datom>)> {
        let index = KeyPrefix::read(from).index();
        let current_index = index.current_variant();
        let history_index = index.history_variant();
        let current = self.slice(
            &with_index(from, current_index),
            &with_index(to, current_index),
            false,
        )?;
        let history = if history_index == current_index {
            Vec::new()
        } else {
            self.slice(
                &with_index(from, history_index),
                &with_index(to, history_index),
                false,
            )?
        };
        Ok((current_index, current, history))
    }

    /// Every datom the slice has ever held, current and past, with the retractions (`HistorySnapshot`). `from`
    /// and `to` are keys of the current or the history variant of an index; with `reverse`, `from` is the larger.
    pub fn slice_history(&self, from: &[u8], to: &[u8], reverse: bool) -> Result<Vec<Datom>> {
        let (low, high) = if reverse { (to, from) } else { (from, to) };
        let (index, current, history) = self.both_sides(low, high)?;
        let mut out = merge(index, current, history);
        if reverse {
            out.reverse();
        }
        Ok(out)
    }

    /// The slice as it was right after transaction `tx` (`AsOfSnapshot`).
    pub fn slice_as_of(
        &self,
        from: &[u8],
        to: &[u8],
        reverse: bool,
        tx: u64,
    ) -> Result<Vec<Datom>> {
        let (low, high) = if reverse { (to, from) } else { (from, to) };
        let (index, current, history) = self.both_sides(low, high)?;
        let current: Vec<Datom> = current.into_iter().filter(|d| d.t() <= tx).collect();
        let mut out = merge(index, current, filter_retracted(history, tx));
        if reverse {
            out.reverse();
        }
        Ok(out)
    }

    /// The datoms of an entity as they were right after transaction `tx`.
    pub fn entity_as_of(&self, e: u64, tx: u64) -> Result<Vec<Datom>> {
        use crate::key::{ValueTag, TX_MAX, TX_MIN};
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
