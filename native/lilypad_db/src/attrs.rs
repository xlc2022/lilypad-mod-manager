//! What the engine needs to know about each attribute (`AttributeCache`): its value tag, whether it is a reference,
//! indexed, unique, kept without history, or has many values. Attribute definitions are themselves datoms in the
//! attribute partition, written with the built-in attributes below.

use crate::key::{Datom, ValueTag};

/// Namespace of the built-in attribute definition attributes.
pub const DATOM_STORE_NS: &str = "NexusMods.MnemonicDB.DatomStore";
/// Namespace of the built-in transaction attributes.
pub const TRANSACTION_NS: &str = "NexusMods.MnemonicDB.Transaction";

/// Ids of the built-in attributes (`AttributeDefinition.HardcodedIds`).
pub const ATTR_UNIQUE_ID: u16 = 1;
pub const ATTR_VALUE_TYPE: u16 = 2;
pub const ATTR_INDEXED: u16 = 3;
pub const ATTR_OPTIONAL: u16 = 4;
pub const ATTR_NO_HISTORY: u16 = 5;
pub const ATTR_CARDINALITY: u16 = 6;
pub const ATTR_DOCUMENTATION: u16 = 7;
pub const ATTR_TX_TIMESTAMP: u16 = 8;

/// `IndexedFlags`.
pub const INDEXED_FLAG: u8 = 0b01;
pub const UNIQUE_FLAGS: u8 = 0b11;

/// `Cardinality.Many`.
pub const CARDINALITY_ONE: u8 = 1;
pub const CARDINALITY_MANY: u8 = 2;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct AttributeInfo {
    pub tag: Option<u8>,
    pub indexed_flags: u8,
    pub no_history: bool,
    pub many: bool,
    pub optional: bool,
}

impl AttributeInfo {
    pub fn is_reference(&self) -> bool {
        self.tag == Some(ValueTag::Reference as u8)
    }
    pub fn is_indexed(&self) -> bool {
        self.indexed_flags & INDEXED_FLAG == INDEXED_FLAG
    }
    pub fn is_unique(&self) -> bool {
        self.indexed_flags & UNIQUE_FLAGS == UNIQUE_FLAGS
    }
}

/// A built-in attribute: id, name, value tag, indexed flags, optional.
pub struct BuiltIn {
    pub id: u16,
    pub ns: &'static str,
    pub name: &'static str,
    pub tag: ValueTag,
    pub indexed_flags: u8,
    pub optional: bool,
}

/// The built-in attributes, in the order `AttributeDefinition.AddInitial` inserts them.
pub const BUILT_INS: [BuiltIn; 8] = [
    BuiltIn {
        id: ATTR_UNIQUE_ID,
        ns: DATOM_STORE_NS,
        name: "UniqueId",
        tag: ValueTag::Ascii,
        indexed_flags: UNIQUE_FLAGS,
        optional: false,
    },
    BuiltIn {
        id: ATTR_VALUE_TYPE,
        ns: DATOM_STORE_NS,
        name: "ValueType",
        tag: ValueTag::UInt8,
        indexed_flags: 0,
        optional: false,
    },
    BuiltIn {
        id: ATTR_DOCUMENTATION,
        ns: DATOM_STORE_NS,
        name: "Documentation",
        tag: ValueTag::Utf8,
        indexed_flags: 0,
        optional: true,
    },
    BuiltIn {
        id: ATTR_INDEXED,
        ns: DATOM_STORE_NS,
        name: "Indexed",
        tag: ValueTag::UInt8,
        indexed_flags: 0,
        optional: false,
    },
    BuiltIn {
        id: ATTR_OPTIONAL,
        ns: DATOM_STORE_NS,
        name: "Optional",
        tag: ValueTag::Null,
        indexed_flags: 0,
        optional: false,
    },
    BuiltIn {
        id: ATTR_NO_HISTORY,
        ns: DATOM_STORE_NS,
        name: "NoHistory",
        tag: ValueTag::Null,
        indexed_flags: 0,
        optional: false,
    },
    BuiltIn {
        id: ATTR_CARDINALITY,
        ns: DATOM_STORE_NS,
        name: "Cardinality",
        tag: ValueTag::UInt8,
        indexed_flags: 0,
        optional: false,
    },
    BuiltIn {
        id: ATTR_TX_TIMESTAMP,
        ns: TRANSACTION_NS,
        name: "Timestamp",
        tag: ValueTag::Int64,
        indexed_flags: 0,
        optional: false,
    },
];

/// Attribute information, indexed by attribute id.
#[derive(Clone, Debug, Default)]
pub struct AttributeCache {
    attrs: Vec<AttributeInfo>,
    symbols: Vec<String>,
}

impl AttributeCache {
    /// The cache before anything is read from the database: the built-in attributes only.
    pub fn built_in() -> AttributeCache {
        let mut cache = AttributeCache::default();
        for b in BUILT_INS.iter() {
            let info = cache.entry(b.id);
            info.tag = Some(b.tag as u8);
            info.indexed_flags = b.indexed_flags;
            info.optional = b.optional;
            *cache.symbol_entry(b.id) = format!("{}/{}", b.ns, b.name);
        }
        cache
    }

    fn entry(&mut self, id: u16) -> &mut AttributeInfo {
        let i = id as usize;
        if self.attrs.len() <= i {
            self.attrs.resize(i + 1, AttributeInfo::default());
        }
        &mut self.attrs[i]
    }

    fn symbol_entry(&mut self, id: u16) -> &mut String {
        let i = id as usize;
        if self.symbols.len() <= i {
            self.symbols.resize(i + 1, String::new());
        }
        &mut self.symbols[i]
    }

    /// Rebuilds the cache from the current datoms of the attribute partition (`AttributeCache.Reset`).
    pub fn from_datoms<'a>(datoms: impl IntoIterator<Item = &'a Datom>) -> AttributeCache {
        let mut cache = AttributeCache::default();
        for d in datoms {
            let id = (d.e() & 0xFFFF) as u16;
            let tag = d.prefix.tag_raw();
            match d.a() {
                ATTR_UNIQUE_ID => {
                    *cache.symbol_entry(id) = String::from_utf8_lossy(&d.value).into_owned()
                }
                ATTR_VALUE_TYPE => cache.entry(id).tag = d.value.first().copied(),
                ATTR_INDEXED => {
                    // Older databases mark indexed attributes with a null value.
                    cache.entry(id).indexed_flags = if tag == ValueTag::Null as u8 {
                        INDEXED_FLAG
                    } else if tag == ValueTag::UInt8 as u8 {
                        d.value.first().copied().unwrap_or(0)
                    } else {
                        0
                    }
                }
                ATTR_NO_HISTORY => cache.entry(id).no_history = true,
                ATTR_OPTIONAL => cache.entry(id).optional = true,
                ATTR_CARDINALITY => {
                    cache.entry(id).many = d.value.first().copied() == Some(CARDINALITY_MANY)
                }
                _ => {}
            }
        }
        cache
    }

    /// Information on an attribute. Unknown attributes get the defaults: not indexed, not a reference, with
    /// history and one value.
    pub fn get(&self, id: u16) -> AttributeInfo {
        self.attrs.get(id as usize).copied().unwrap_or_default()
    }

    /// The attribute's name, `Namespace/Name`.
    pub fn symbol(&self, id: u16) -> Option<&str> {
        self.symbols
            .get(id as usize)
            .map(|s| s.as_str())
            .filter(|s| !s.is_empty())
    }

    pub fn id_of(&self, symbol: &str) -> Option<u16> {
        self.symbols
            .iter()
            .position(|s| s == symbol)
            .map(|i| i as u16)
    }
}
