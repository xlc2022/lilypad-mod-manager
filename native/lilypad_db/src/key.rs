//! Datom keys, bit for bit the layout of MnemonicDB 0.28.2 (`KeyPrefix`, `IndexType`, `ValueTag`).
//!
//! A key is a 16-byte prefix followed by the value bytes. The prefix is two little-endian `u64`s:
//!
//! - `upper`: attribute id (bits 48..64), index type (bits 40..48), transaction id without its partition (bits 0..40)
//! - `lower`: entity partition (bits 56..64), entity id (48 bits, stored in bits 8..56), value tag (bits 1..8),
//!   retract flag (bit 0)
//!
//! The C# side builds and decodes the same bytes, so this layout must not change while C# talks to the engine.

/// Size of the key prefix in bytes.
pub const PREFIX_SIZE: usize = 16;
/// Bytes of a hashed blob's value kept in the key: its hash.
pub const HASHED_BLOB_HEADER_SIZE: usize = 8;

/// Partition of attribute definitions.
pub const PARTITION_ATTRIBUTE: u8 = 0;
/// Partition of transactions.
pub const PARTITION_TRANSACTIONS: u8 = 1;
/// Partition of ordinary entities.
pub const PARTITION_ENTITY: u8 = 2;
/// Partition of temporary ids that a transaction replaces with real ones.
pub const PARTITION_TEMP: u8 = 3;

/// Makes an entity id in a partition (`PartitionId.MakeEntityId`).
pub const fn make_entity_id(partition: u8, id: u64) -> u64 {
    ((partition as u64) << 56) | (id & 0x00FF_FFFF_FFFF_FFFF)
}

/// Partition of an entity id.
pub const fn partition_of(e: u64) -> u8 {
    (e >> 56) as u8
}

/// The smallest transaction id (`TxId.MinValue`).
pub const TX_MIN: u64 = make_entity_id(PARTITION_TRANSACTIONS, 0);
/// The largest transaction id (`TxId.MaxValue`).
pub const TX_MAX: u64 = u64::MAX;

/// Which index a key belongs to (`IndexType`).
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[repr(u8)]
pub enum IndexType {
    None = 0,
    TxLog = 1,
    EavtCurrent = 2,
    EavtHistory = 3,
    AevtCurrent = 4,
    AevtHistory = 5,
    VaetCurrent = 6,
    VaetHistory = 7,
    AvetCurrent = 8,
    AvetHistory = 9,
}

impl IndexType {
    pub fn from_u8(v: u8) -> Option<IndexType> {
        use IndexType::*;
        Some(match v {
            0 => None,
            1 => TxLog,
            2 => EavtCurrent,
            3 => EavtHistory,
            4 => AevtCurrent,
            5 => AevtHistory,
            6 => VaetCurrent,
            7 => VaetHistory,
            8 => AvetCurrent,
            9 => AvetHistory,
            _ => return Option::None,
        })
    }

    /// The current variant of a current or history index; `TxLog` and `None` stay as they are.
    pub fn current_variant(self) -> IndexType {
        let v = self as u8;
        if v <= 1 || v.is_multiple_of(2) {
            self
        } else {
            IndexType::from_u8(v - 1).unwrap()
        }
    }

    /// The history variant of a current or history index; `TxLog` and `None` stay as they are.
    pub fn history_variant(self) -> IndexType {
        let v = self as u8;
        if v <= 1 || !v.is_multiple_of(2) {
            self
        } else {
            IndexType::from_u8(v + 1).unwrap()
        }
    }

    pub fn is_history(self) -> bool {
        let v = self as u8;
        v > 1 && !v.is_multiple_of(2)
    }
}

/// How a value is encoded (`ValueTag`). Every value is self-describing through this tag.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[repr(u8)]
pub enum ValueTag {
    Null = 0,
    UInt8 = 1,
    UInt16 = 2,
    UInt32 = 3,
    UInt64 = 4,
    UInt128 = 5,
    Int16 = 6,
    Int32 = 7,
    Int64 = 8,
    Int128 = 9,
    Float32 = 10,
    Float64 = 11,
    Ascii = 12,
    Utf8 = 13,
    Utf8Insensitive = 14,
    Blob = 15,
    HashedBlob = 16,
    Reference = 17,
    Tuple3RefUShortUtf8I = 64,
    Tuple2UShortUtf8I = 65,
}

impl ValueTag {
    pub fn from_u8(v: u8) -> Option<ValueTag> {
        use ValueTag::*;
        Some(match v {
            0 => Null,
            1 => UInt8,
            2 => UInt16,
            3 => UInt32,
            4 => UInt64,
            5 => UInt128,
            6 => Int16,
            7 => Int32,
            8 => Int64,
            9 => Int128,
            10 => Float32,
            11 => Float64,
            12 => Ascii,
            13 => Utf8,
            14 => Utf8Insensitive,
            15 => Blob,
            16 => HashedBlob,
            17 => Reference,
            64 => Tuple3RefUShortUtf8I,
            65 => Tuple2UShortUtf8I,
            _ => return None,
        })
    }
}

/// The 16-byte key prefix (`KeyPrefix`).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct KeyPrefix {
    pub upper: u64,
    pub lower: u64,
}

impl KeyPrefix {
    pub fn new(
        e: u64,
        a: u16,
        t: u64,
        is_retract: bool,
        tag: ValueTag,
        index: IndexType,
    ) -> KeyPrefix {
        let upper = ((a as u64) << 48) | (t & 0x0000_00FF_FFFF_FFFF) | ((index as u64) << 40);
        let lower = (e & 0xFF00_0000_0000_0000)
            | ((e & 0x0000_FFFF_FFFF_FFFF) << 8)
            | (is_retract as u64)
            | ((tag as u64) << 1);
        KeyPrefix { upper, lower }
    }

    /// Reads a prefix from the first 16 bytes of a key.
    pub fn read(bytes: &[u8]) -> KeyPrefix {
        let upper = u64::from_le_bytes(bytes[0..8].try_into().unwrap());
        let lower = u64::from_le_bytes(bytes[8..16].try_into().unwrap());
        KeyPrefix { upper, lower }
    }

    pub fn to_bytes(self) -> [u8; PREFIX_SIZE] {
        let mut out = [0u8; PREFIX_SIZE];
        out[0..8].copy_from_slice(&self.upper.to_le_bytes());
        out[8..16].copy_from_slice(&self.lower.to_le_bytes());
        out
    }

    pub fn index_raw(self) -> u8 {
        ((self.upper >> 40) & 0xFF) as u8
    }

    pub fn index(self) -> IndexType {
        IndexType::from_u8(self.index_raw()).unwrap_or(IndexType::None)
    }

    pub fn with_index(self, index: IndexType) -> KeyPrefix {
        KeyPrefix {
            upper: (self.upper & 0xFFFF_00FF_FFFF_FFFF) | ((index as u64) << 40),
            ..self
        }
    }

    pub fn e(self) -> u64 {
        (self.lower & 0xFF00_0000_0000_0000) | ((self.lower >> 8) & 0x0000_FFFF_FFFF_FFFF)
    }

    pub fn with_e(self, e: u64) -> KeyPrefix {
        KeyPrefix {
            lower: (self.lower & 0xFF)
                | (e & 0xFF00_0000_0000_0000)
                | ((e & 0x0000_FFFF_FFFF_FFFF) << 8),
            ..self
        }
    }

    pub fn a(self) -> u16 {
        (self.upper >> 48) as u16
    }

    pub fn t(self) -> u64 {
        make_entity_id(PARTITION_TRANSACTIONS, self.upper & 0x0000_00FF_FFFF_FFFF)
    }

    pub fn with_t(self, t: u64) -> KeyPrefix {
        KeyPrefix {
            upper: (self.upper & 0xFFFF_FF00_0000_0000) | (t & 0x0000_00FF_FFFF_FFFF),
            ..self
        }
    }

    pub fn is_retract(self) -> bool {
        self.lower & 1 == 1
    }

    pub fn with_retract(self, retract: bool) -> KeyPrefix {
        KeyPrefix {
            lower: if retract {
                self.lower | 1
            } else {
                self.lower & !1
            },
            ..self
        }
    }

    pub fn tag_raw(self) -> u8 {
        ((self.lower >> 1) & 0x7F) as u8
    }

    pub fn tag(self) -> Option<ValueTag> {
        ValueTag::from_u8(self.tag_raw())
    }
}

/// A datom: a prefix and its value bytes. `to_key` gives the stored key.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct Datom {
    pub prefix: KeyPrefix,
    pub value: Vec<u8>,
}

impl Datom {
    pub fn new(prefix: KeyPrefix, value: Vec<u8>) -> Datom {
        Datom { prefix, value }
    }

    /// Splits a stored key into a datom.
    pub fn from_key(key: &[u8]) -> Datom {
        Datom {
            prefix: KeyPrefix::read(key),
            value: key[PREFIX_SIZE..].to_vec(),
        }
    }

    /// Joins a stored key and its stored value (the out-of-band part of a hashed blob) into a datom.
    pub fn from_entry(key: &[u8], extra: &[u8]) -> Datom {
        let mut value = Vec::with_capacity(key.len() - PREFIX_SIZE + extra.len());
        value.extend_from_slice(&key[PREFIX_SIZE..]);
        value.extend_from_slice(extra);
        Datom {
            prefix: KeyPrefix::read(key),
            value,
        }
    }

    /// Number of value bytes kept in the key. A hashed blob keeps only its 8-byte hash there and the rest in the
    /// stored value, like MnemonicDB's RocksDB batch did.
    fn key_value_len(&self) -> usize {
        if self.prefix.tag_raw() == ValueTag::HashedBlob as u8 {
            self.value.len().min(HASHED_BLOB_HEADER_SIZE)
        } else {
            self.value.len()
        }
    }

    /// The stored key.
    pub fn to_key(&self) -> Vec<u8> {
        let len = self.key_value_len();
        let mut out = Vec::with_capacity(PREFIX_SIZE + len);
        out.extend_from_slice(&self.prefix.to_bytes());
        out.extend_from_slice(&self.value[..len]);
        out
    }

    /// The stored value: the out-of-band part of a hashed blob, empty for every other value.
    pub fn extra(&self) -> &[u8] {
        &self.value[self.key_value_len()..]
    }

    pub fn with_index(&self, index: IndexType) -> Datom {
        Datom {
            prefix: self.prefix.with_index(index),
            value: self.value.clone(),
        }
    }

    pub fn e(&self) -> u64 {
        self.prefix.e()
    }
    pub fn a(&self) -> u16 {
        self.prefix.a()
    }
    pub fn t(&self) -> u64 {
        self.prefix.t()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn prefix_round_trips_every_field() {
        let e = make_entity_id(PARTITION_ENTITY, 0x1234_5678_9ABC);
        let t = make_entity_id(PARTITION_TRANSACTIONS, 0x12_3456_789A);
        let p = KeyPrefix::new(
            e,
            0xBEEF,
            t,
            true,
            ValueTag::Utf8Insensitive,
            IndexType::AvetHistory,
        );
        assert_eq!(p.e(), e);
        assert_eq!(p.a(), 0xBEEF);
        assert_eq!(p.t(), t);
        assert!(p.is_retract());
        assert_eq!(p.tag(), Some(ValueTag::Utf8Insensitive));
        assert_eq!(p.index(), IndexType::AvetHistory);
        assert_eq!(KeyPrefix::read(&p.to_bytes()), p);
        let q = p
            .with_e(make_entity_id(PARTITION_TEMP, 7))
            .with_t(TX_MIN)
            .with_retract(false);
        assert_eq!(q.e(), make_entity_id(PARTITION_TEMP, 7));
        assert_eq!(q.t(), TX_MIN);
        assert!(!q.is_retract());
        assert_eq!(q.a(), 0xBEEF);
        assert_eq!(q.tag(), Some(ValueTag::Utf8Insensitive));
    }

    #[test]
    fn prefix_bytes_match_csharp_layout() {
        // KeyPrefix(EntityId 0x0200_0000_0000_0005, AttributeId 3, TxId 0x0100_0000_0000_0009, retract false,
        // ValueTag.UInt64, IndexType.EAVTCurrent), as C# writes it with MemoryMarshal (little-endian).
        let p = KeyPrefix::new(
            0x0200_0000_0000_0005,
            3,
            0x0100_0000_0000_0009,
            false,
            ValueTag::UInt64,
            IndexType::EavtCurrent,
        );
        assert_eq!(p.upper, 0x0003_0200_0000_0009);
        assert_eq!(p.lower, 0x0200_0000_0000_0508);
        assert_eq!(
            p.to_bytes(),
            [0x09, 0, 0, 0, 0, 0x02, 0x03, 0x00, 0x08, 0x05, 0, 0, 0, 0, 0, 0x02]
        );
    }

    #[test]
    fn index_variants() {
        assert_eq!(
            IndexType::EavtCurrent.history_variant(),
            IndexType::EavtHistory
        );
        assert_eq!(
            IndexType::AvetHistory.current_variant(),
            IndexType::AvetCurrent
        );
        assert_eq!(IndexType::TxLog.history_variant(), IndexType::TxLog);
        assert!(IndexType::VaetHistory.is_history());
        assert!(!IndexType::VaetCurrent.is_history());
    }
}
