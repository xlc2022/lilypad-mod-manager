//! The change feed: what a transaction changed, and which observers want to hear about it
//! (`Connection.ProcessObservers` in 0.28.2).
//!
//! The changes of a transaction come from its datoms in the transaction log, in that order. A retraction followed
//! by an assertion of the same entity and single-value attribute (or the other way round) is one update; any
//! other assertion is an addition and any other retraction a removal.
//!
//! An observer watches the datoms between two keys of one index, both included (`ObserveDatoms` with a slice
//! descriptor). A change reaches every observer whose range holds the change's first datom in the EAVT, AEVT,
//! VAET or AVET order or in the transaction log.
//!
//! Difference from 0.28.2, a bug fix: an observer of a reversed slice is matched like the same slice forwards;
//! 0.28.2 stored its range backwards and never matched it.

use crate::attrs::AttributeCache;
use crate::compare::global_compare;
use crate::key::{Datom, IndexType, PREFIX_SIZE};
use std::cmp::Ordering;
use std::collections::BTreeMap;

/// What a change does (DynamicData's `ChangeReason`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum ChangeKind {
    Add = 0,
    Remove = 1,
    /// `datom` replaces `previous`.
    Update = 2,
}

/// One change, by position in the transaction's datoms.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Change {
    pub kind: ChangeKind,
    /// The datom added, removed or written.
    pub datom: usize,
    /// For an update, the retraction of the value it replaces.
    pub previous: Option<usize>,
    /// The datom observers are matched against: the first of the pair for an update.
    pub first: usize,
}

/// The changes a transaction's datoms (in transaction log order) make.
pub fn changes(datoms: &[Datom], attrs: &AttributeCache) -> Vec<Change> {
    let mut out = Vec::new();
    let mut i = 0;
    while i < datoms.len() {
        let d = &datoms[i];
        if !attrs.get(d.a()).many {
            if let Some(next) = datoms.get(i + 1) {
                if next.e() == d.e()
                    && next.a() == d.a()
                    && next.prefix.is_retract() != d.prefix.is_retract()
                {
                    let (new, old) = if d.prefix.is_retract() {
                        (i + 1, i)
                    } else {
                        (i, i + 1)
                    };
                    out.push(Change {
                        kind: ChangeKind::Update,
                        datom: new,
                        previous: Some(old),
                        first: i,
                    });
                    i += 2;
                    continue;
                }
            }
        }
        out.push(Change {
            kind: if d.prefix.is_retract() {
                ChangeKind::Remove
            } else {
                ChangeKind::Add
            },
            datom: i,
            previous: None,
            first: i,
        });
        i += 1;
    }
    out
}

const OBSERVED_INDEXES: [IndexType; 5] = [
    IndexType::EavtCurrent,
    IndexType::AevtCurrent,
    IndexType::VaetCurrent,
    IndexType::AvetCurrent,
    IndexType::TxLog,
];

struct Range {
    from: Vec<u8>,
    to: Vec<u8>,
}

/// The observers of one connection: ranges of keys, each under the id the caller gave it.
#[derive(Default)]
pub struct Observers {
    ranges: BTreeMap<u64, Range>,
}

impl Observers {
    pub fn new() -> Observers {
        Observers::default()
    }

    /// Watches the keys between `from` and `to`, both included, under `id` (replacing what `id` watched before).
    /// The keys may come in either order (a reversed slice names its larger key first).
    pub fn add(&mut self, id: u64, from: &[u8], to: &[u8]) {
        let (from, to) = if global_compare(from, to) == Ordering::Greater {
            (to, from)
        } else {
            (from, to)
        };
        self.ranges.insert(
            id,
            Range {
                from: from.to_vec(),
                to: to.to_vec(),
            },
        );
    }

    pub fn remove(&mut self, id: u64) {
        self.ranges.remove(&id);
    }

    pub fn len(&self) -> usize {
        self.ranges.len()
    }

    pub fn is_empty(&self) -> bool {
        self.ranges.is_empty()
    }

    /// For each observer that a change reaches, in id order: its id and the positions in `changes` of the changes
    /// that reach it, in order.
    pub fn matches(&self, datoms: &[Datom], changes: &[Change]) -> Vec<(u64, Vec<usize>)> {
        if self.ranges.is_empty() || changes.is_empty() {
            return Vec::new();
        }
        // The first datom of every change, in each observed order, sorted.
        let mut keys: Vec<(Vec<u8>, usize)> = Vec::with_capacity(changes.len() * 5);
        for (n, c) in changes.iter().enumerate() {
            let d = &datoms[c.first];
            for index in OBSERVED_INDEXES {
                let mut key = Vec::with_capacity(PREFIX_SIZE + d.value.len());
                key.extend_from_slice(&d.prefix.with_index(index).to_bytes());
                key.extend_from_slice(&d.value);
                keys.push((key, n));
            }
        }
        keys.sort_by(|a, b| global_compare(&a.0, &b.0));

        let mut out = Vec::new();
        for (&id, range) in &self.ranges {
            let start =
                keys.partition_point(|(k, _)| global_compare(k, &range.from) == Ordering::Less);
            let mut hits: Vec<usize> = keys[start..]
                .iter()
                .take_while(|(k, _)| global_compare(k, &range.to) != Ordering::Greater)
                .map(|(_, n)| *n)
                .collect();
            if hits.is_empty() {
                continue;
            }
            hits.sort_unstable();
            hits.dedup();
            out.push((id, hits));
        }
        out
    }
}
