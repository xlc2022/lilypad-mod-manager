//! The datom store on `redb` (`DatomStore` in MnemonicDB 0.28.2).
//!
//! All indexes live in one table whose keys are datom keys ordered by [`global_compare`], the same single ordered
//! key space MnemonicDB kept in RocksDB. A transaction writes its datoms to the transaction log, the current indexes
//! and, for replaced or retracted values, the history indexes, with the same rules as `DatomStore.LogDatom`.
//!
//! Deliberate differences from 0.28.2, each fixing a bug:
//! - A cardinality-many value counts as a duplicate only when the same attribute already has it on the entity.
//!   0.28.2 also compared it against the values of every later attribute of that entity.
//! - Retracting a value that is not there does nothing. 0.28.2 wrote an empty key to the history indexes.
//! - New ids continue after the largest id in the current *and* history indexes, so an id whose datoms were all
//!   retracted is never handed out again.
//! - The bootstrap transaction writes the real indexed flags of `UniqueId` (unique). 0.28.2 wrote "none", so after
//!   a restart attribute names were no longer indexed or checked for uniqueness.
//! - The attribute cache is refreshed after every transaction that writes attribute definitions, not only at
//!   startup and after a schema migration.

use crate::attrs::{
    AttributeCache, AttributeInfo, ATTR_CARDINALITY, ATTR_INDEXED, ATTR_NO_HISTORY, ATTR_OPTIONAL,
    ATTR_TX_TIMESTAMP, ATTR_UNIQUE_ID, ATTR_VALUE_TYPE, BUILT_INS, CARDINALITY_MANY,
    CARDINALITY_ONE, INDEXED_FLAG,
};
use crate::compare::{compare_values, global_compare};
use crate::key::{
    make_entity_id, partition_of, Datom, IndexType, KeyPrefix, ValueTag, PARTITION_ATTRIBUTE,
    PARTITION_TEMP, PARTITION_TRANSACTIONS, PREFIX_SIZE, TX_MAX, TX_MIN,
};
use redb::{
    Database, Durability, Key, ReadOnlyTable, ReadableDatabase, ReadableTable, Table,
    TableDefinition, TypeName, Value,
};
use std::borrow::Cow;
use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap};
use std::path::Path;
use std::sync::{Arc, Mutex, RwLock};

/// Key type of the datoms table: raw datom keys in [`global_compare`] order.
#[derive(Debug)]
pub struct GlobalKey;

impl Value for GlobalKey {
    type SelfType<'a> = &'a [u8];
    type AsBytes<'a> = &'a [u8];

    fn fixed_width() -> Option<usize> {
        None
    }

    fn from_bytes<'a>(data: &'a [u8]) -> &'a [u8]
    where
        Self: 'a,
    {
        data
    }

    fn as_bytes<'a, 'b: 'a>(value: &'a &'b [u8]) -> &'a [u8]
    where
        Self: 'b,
    {
        value
    }

    fn type_name() -> TypeName {
        TypeName::new("lilypad_db::GlobalKey")
    }
}

impl Key for GlobalKey {
    fn compare(data1: &[u8], data2: &[u8]) -> Ordering {
        global_compare(data1, data2)
    }

    fn separator<'a>(left: &'a [u8], _right: &'a [u8]) -> Cow<'a, [u8]> {
        Cow::Borrowed(left)
    }
}

const DATOMS: TableDefinition<GlobalKey, &[u8]> = TableDefinition::new("datoms");

/// Errors of the store.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    /// The storage engine failed (I/O, corruption, a full disk).
    Storage(String),
    /// A unique attribute would hold the same value on two entities (`UniqueConstraintException`).
    UniqueConstraint { attribute: u16, value: Vec<u8> },
    /// The request is not valid (for example a unique value retracted twice in a transaction, or a damaged
    /// export file).
    Invalid(String),
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Error::Storage(m) => write!(f, "database storage error: {m}"),
            Error::UniqueConstraint { attribute, .. } => {
                write!(f, "unique constraint violated for attribute {attribute}")
            }
            Error::Invalid(m) => write!(f, "database: {m}"),
        }
    }
}

impl std::error::Error for Error {}

macro_rules! storage_error {
    ($($t:ty),*) => {
        $(impl From<$t> for Error {
            fn from(e: $t) -> Self {
                Error::Storage(e.to_string())
            }
        })*
    };
}
storage_error!(
    redb::Error,
    redb::DatabaseError,
    redb::TransactionError,
    redb::TableError,
    redb::StorageError,
    redb::CommitError,
    redb::SetDurabilityError
);

pub type Result<T> = std::result::Result<T, Error>;

/// Options for opening a store.
pub struct StoreOptions {
    /// Wait for each transaction to reach the disk before returning (default). Turning it off is only for tests and
    /// benchmarks.
    pub durable: bool,
    /// Current time in .NET ticks (100 ns since 0001-01-01 UTC), written as each transaction's timestamp.
    pub clock: Box<dyn Fn() -> i64 + Send + Sync>,
}

impl Default for StoreOptions {
    fn default() -> Self {
        StoreOptions {
            durable: true,
            clock: Box::new(utc_now_ticks),
        }
    }
}

/// .NET `DateTimeOffset.UtcNow.UtcTicks`.
pub fn utc_now_ticks() -> i64 {
    const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;
    let since = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default();
    UNIX_EPOCH_TICKS + (since.as_nanos() / 100) as i64
}

/// The outcome of a transaction (`StoreResult`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TxResult {
    /// The id of the new transaction.
    pub tx_id: u64,
    /// Every temporary id of the transaction and the id it became, sorted by temporary id.
    pub remaps: Vec<(u64, u64)>,
}

struct WriterState {
    /// Last id handed out per partition, 0 when not read from the database yet (`NextIdCache`).
    next_ids: [u64; 256],
    last_tx: u64,
}

/// A datom store.
pub struct Store {
    db: Database,
    writer: Mutex<WriterState>,
    attrs: RwLock<Arc<AttributeCache>>,
    pub(crate) options: StoreOptions,
}

impl Store {
    /// Opens or creates a store file.
    pub fn open(path: &Path, options: StoreOptions) -> Result<Store> {
        let db = Database::create(path)?;
        Store::init(db, options)
    }

    /// A store that lives in memory only (tests and benchmarks).
    pub fn in_memory(options: StoreOptions) -> Result<Store> {
        let db = Database::builder().create_with_backend(redb::backends::InMemoryBackend::new())?;
        Store::init(db, options)
    }

    fn init(db: Database, options: StoreOptions) -> Result<Store> {
        {
            let tx = db.begin_write()?;
            tx.open_table(DATOMS)?;
            tx.commit()?;
        }
        let store = Store {
            db,
            writer: Mutex::new(WriterState {
                next_ids: [0; 256],
                last_tx: TX_MIN,
            }),
            attrs: RwLock::new(Arc::new(AttributeCache::built_in())),
            options,
        };
        let last_tx = {
            let read = store.db.begin_read()?;
            let table = read.open_table(DATOMS)?;
            max_id_in_partition(&table, PARTITION_TRANSACTIONS)?
        };
        match last_tx {
            None => store.bootstrap()?,
            Some(tx) => {
                store.writer.lock().unwrap().last_tx = tx;
                store.refresh_attributes()?;
            }
        }
        Ok(store)
    }

    /// Writes the built-in attribute definitions (`AttributeDefinition.AddInitial`).
    fn bootstrap(&self) -> Result<()> {
        let mut datoms = Vec::new();
        for b in BUILT_INS.iter() {
            let e = b.id as u64;
            let symbol = format!("{}/{}", b.ns, b.name);
            datoms.push(assert(
                e,
                ATTR_UNIQUE_ID,
                ValueTag::Ascii,
                symbol.into_bytes(),
            ));
            datoms.push(assert(
                e,
                ATTR_VALUE_TYPE,
                ValueTag::UInt8,
                vec![b.tag as u8],
            ));
            datoms.push(assert(
                e,
                ATTR_CARDINALITY,
                ValueTag::UInt8,
                vec![CARDINALITY_ONE],
            ));
            if b.indexed_flags != 0 {
                datoms.push(assert(
                    e,
                    ATTR_INDEXED,
                    ValueTag::UInt8,
                    vec![b.indexed_flags],
                ));
            }
            if b.optional {
                datoms.push(assert(e, ATTR_OPTIONAL, ValueTag::Null, Vec::new()));
            }
        }
        self.transact(&datoms)?;
        Ok(())
    }

    fn refresh_attributes(&self) -> Result<()> {
        let snapshot = self.snapshot()?;
        let from = Datom::new(
            KeyPrefix::new(
                make_entity_id(PARTITION_ATTRIBUTE, 0),
                0,
                TX_MIN,
                false,
                ValueTag::Null,
                IndexType::EavtCurrent,
            ),
            Vec::new(),
        );
        let to = Datom::new(
            KeyPrefix::new(
                make_entity_id(PARTITION_ATTRIBUTE, 0x0000_FFFF_FFFF_FFFF),
                u16::MAX,
                TX_MAX,
                false,
                ValueTag::Null,
                IndexType::EavtCurrent,
            ),
            Vec::new(),
        );
        let datoms = snapshot.slice(&from.to_key(), &to.to_key(), false)?;
        let cache = AttributeCache::from_datoms(datoms.iter());
        *self.attrs.write().unwrap() = Arc::new(cache);
        Ok(())
    }

    /// Rewrites the file to give back the space of freed pages. Needs exclusive access.
    pub fn compact(&mut self) -> Result<()> {
        self.db
            .compact(redb::CompactionMode::Maximum)
            .map_err(|e| Error::Storage(e.to_string()))?;
        Ok(())
    }

    /// What the store knows about each attribute.
    pub fn attributes(&self) -> Arc<AttributeCache> {
        self.attrs.read().unwrap().clone()
    }

    /// The id of the last committed transaction.
    pub fn last_tx(&self) -> u64 {
        self.writer.lock().unwrap().last_tx
    }

    /// A consistent read view of the store as of the last committed transaction.
    pub fn snapshot(&self) -> Result<Snapshot> {
        // No transaction may commit between reading the id and opening the read view, or the view would hold datoms
        // newer than the id it reports.
        let writer = self.writer.lock().unwrap();
        let tx_id = writer.last_tx;
        let read = self.db.begin_read()?;
        drop(writer);
        let table = read.open_table(DATOMS)?;
        Ok(Snapshot { table, tx_id })
    }

    /// Writes every key of every index in MnemonicDB's export format (`DatomStore.ExportAsync`). Returns the number of
    /// datoms written.
    pub fn export(&self, out: &mut impl std::io::Write) -> Result<u64> {
        let snapshot = self.snapshot()?;
        crate::segment::write_export_header(out)?;
        let mut chunk: Vec<Datom> = Vec::new();
        let mut chunk_index = IndexType::None;
        let mut exported = 0u64;
        for item in snapshot.table.iter()? {
            let (k, v) = item?;
            let d = Datom::from_entry(k.value(), v.value());
            let index = d.prefix.index();
            if index == IndexType::None {
                continue;
            }
            if index != chunk_index || chunk.len() == crate::segment::EXPORT_CHUNK {
                if !chunk.is_empty() {
                    crate::segment::write_export_chunk(out, chunk_index, &chunk)?;
                    exported += chunk.len() as u64;
                    chunk.clear();
                }
                chunk_index = index;
            }
            chunk.push(d);
        }
        if !chunk.is_empty() {
            crate::segment::write_export_chunk(out, chunk_index, &chunk)?;
            exported += chunk.len() as u64;
        }
        Ok(exported)
    }

    /// Replaces everything in the store with the contents of an export (`DatomStore.ImportAsync`), in one commit.
    /// An export without transactions leaves a freshly bootstrapped store. Returns the number of datoms read.
    pub fn import(&self, input: &mut impl std::io::Read) -> Result<u64> {
        let mut writer = self.writer.lock().unwrap();
        let mut write = self.db.begin_write()?;
        if !self.options.durable {
            write.set_durability(Durability::None)?;
        }
        write.delete_table(DATOMS)?;
        let imported = {
            let mut table = write.open_table(DATOMS)?;
            crate::segment::read_export(input, |d| {
                table.insert(&d.to_key()[..], d.extra())?;
                Ok(())
            })?
        };
        write.commit()?;
        writer.next_ids = [0; 256];
        let last_tx = {
            let read = self.db.begin_read()?;
            let table = read.open_table(DATOMS)?;
            max_id_in_partition(&table, PARTITION_TRANSACTIONS)?
        };
        writer.last_tx = last_tx.unwrap_or(TX_MIN);
        drop(writer);
        *self.attrs.write().unwrap() = Arc::new(AttributeCache::built_in());
        match last_tx {
            None => self.bootstrap()?,
            Some(_) => self.refresh_attributes()?,
        }
        Ok(imported)
    }

    /// Commits a transaction (`IndexSegmentTransaction`). Entity ids in [`PARTITION_TEMP`] are replaced by new
    /// ids, in the entity and in reference values; the transaction id of each datom is ignored.
    pub fn transact(&self, datoms: &[Datom]) -> Result<TxResult> {
        self.transact_with(datoms, |_| Ok(()))
    }

    /// Runs `before` on the transaction's writer (for raw index changes of the transaction functions), then logs
    /// `datoms` and the transaction's timestamp, all in one commit.
    pub(crate) fn transact_with(
        &self,
        datoms: &[Datom],
        before: impl FnOnce(&mut TxWriter) -> Result<()>,
    ) -> Result<TxResult> {
        let mut writer = self.writer.lock().unwrap();
        let attrs = self.attributes();
        let read = self.db.begin_read()?;
        let before_table = read.open_table(DATOMS)?;
        let mut write = self.db.begin_write()?;
        if !self.options.durable {
            write.set_durability(Durability::None)?;
        }
        let this_tx = next_id(&mut writer.next_ids, &before_table, PARTITION_TRANSACTIONS)?;
        let mut touches_attributes = false;
        let remaps;
        {
            let table = write.open_table(DATOMS)?;
            let mut tx = TxWriter {
                before: &before_table,
                table,
                attrs: &attrs,
                this_tx,
                next_ids: &mut writer.next_ids,
                remaps: HashMap::new(),
                entity_cache: HashMap::new(),
                unique: BTreeMap::new(),
            };
            before(&mut tx)?;
            for d in datoms {
                let logged = tx.log_datom(d)?;
                touches_attributes |= partition_of(logged) == PARTITION_ATTRIBUTE;
            }
            let ticks = (self.options.clock)();
            tx.log_datom(&assert(
                this_tx,
                ATTR_TX_TIMESTAMP,
                ValueTag::Int64,
                ticks.to_le_bytes().to_vec(),
            ))?;
            tx.check_unique()?;
            let mut r: Vec<(u64, u64)> = tx.remaps.into_iter().collect();
            r.sort_unstable();
            remaps = r;
        }
        write.commit()?;
        writer.last_tx = this_tx;
        drop(writer);
        if touches_attributes {
            self.refresh_attributes()?;
        }
        Ok(TxResult {
            tx_id: this_tx,
            remaps,
        })
    }

    /// Changes stored keys in place, without a new transaction (`ScanUpdate`). `f` sees every key of every index
    /// (the transaction log and history included) and may rewrite its prefix and value or delete it.
    pub fn scan_update(
        &self,
        mut f: impl FnMut(&mut KeyPrefix, &[u8]) -> ScanResult,
    ) -> Result<bool> {
        let _writer = self.writer.lock().unwrap();
        let read = self.db.begin_read()?;
        let before = read.open_table(DATOMS)?;
        let mut write = self.db.begin_write()?;
        if !self.options.durable {
            write.set_durability(Durability::None)?;
        }
        let mut changes = false;
        {
            let mut table = write.open_table(DATOMS)?;
            for item in before.iter()? {
                let (key, extra) = item?;
                let datom = Datom::from_entry(key.value(), extra.value());
                let key = key.value();
                let mut prefix = datom.prefix;
                match f(&mut prefix, &datom.value) {
                    ScanResult::None => {}
                    ScanResult::Abort => {
                        drop(table);
                        write.abort()?;
                        return Err(Error::Invalid("the scan update was stopped".into()));
                    }
                    ScanResult::Delete => {
                        table.remove(key)?;
                        changes = true;
                    }
                    ScanResult::Update(value) => {
                        table.remove(key)?;
                        let new = Datom::new(prefix, value);
                        table.insert(&new.to_key()[..], new.extra())?;
                        changes = true;
                    }
                }
            }
        }
        if changes {
            write.commit()?;
        } else {
            write.abort()?;
        }
        drop(_writer);
        if changes {
            self.refresh_attributes()?;
        }
        Ok(changes)
    }

    /// Removes entities completely: their current datoms, their history and their entries in the transaction log
    /// (`Excise`). Records the number of current datoms removed on the new transaction, under
    /// `NexusMods.MnemonicDB.Transaction/ExcisedDatoms` when that attribute is declared.
    pub fn excise(&self, entities: &[u64]) -> Result<TxResult> {
        let excised_attr = self.attributes().id_of(EXCISED_DATOMS);
        let snapshot = self.snapshot()?;
        let mut current = Vec::new();
        let mut history = Vec::new();
        for &e in entities {
            current.extend(snapshot.entity(e)?);
            history.extend(entity_datoms_in(
                &snapshot.table,
                e,
                IndexType::EavtHistory,
            )?);
        }
        drop(snapshot);
        let count = current.len() as u64;
        let mut datoms = Vec::new();
        if let Some(a) = excised_attr {
            datoms.push(assert(
                make_entity_id(PARTITION_TEMP, 0),
                a,
                ValueTag::UInt64,
                count.to_le_bytes().to_vec(),
            ));
        }
        self.transact_with(&datoms, |tx| {
            for (list, indexes) in [
                (
                    &history,
                    [
                        IndexType::EavtHistory,
                        IndexType::AevtHistory,
                        IndexType::VaetHistory,
                        IndexType::AvetHistory,
                    ],
                ),
                (
                    &current,
                    [
                        IndexType::EavtCurrent,
                        IndexType::AevtCurrent,
                        IndexType::VaetCurrent,
                        IndexType::AvetCurrent,
                    ],
                ),
            ] {
                for d in list.iter() {
                    for index in indexes {
                        tx.delete(index, d)?;
                    }
                    tx.delete(IndexType::TxLog, d)?;
                }
            }
            Ok(())
        })
    }

    /// Brings the attribute definitions in line with the attributes the app declares (`SimpleMigration`): adds new
    /// attributes, and adds or removes the value index of attributes whose `indexed` flag changed. Returns `None`
    /// when nothing changed. A changed value type is an error: it needs a written migration.
    pub fn migrate_attributes(&self, declared: &[AttributeDefinition]) -> Result<Option<TxResult>> {
        let cache = self.attributes();
        let mut datoms = Vec::new();
        let mut reindex: Vec<(u16, bool)> = Vec::new();
        let mut next_temp = 1u64;
        for def in declared {
            let ns = def.symbol.rsplit_once('/').map(|(ns, _)| ns).unwrap_or("");
            if INTERNAL_NAMESPACES.contains(&ns) {
                continue;
            }
            match cache.id_of(&def.symbol) {
                None => {
                    let e = make_entity_id(
                        PARTITION_TEMP,
                        ((PARTITION_ATTRIBUTE as u64) << 40) | next_temp,
                    );
                    next_temp += 1;
                    datoms.push(assert(
                        e,
                        ATTR_UNIQUE_ID,
                        ValueTag::Ascii,
                        def.symbol.as_bytes().to_vec(),
                    ));
                    datoms.push(assert(
                        e,
                        ATTR_VALUE_TYPE,
                        ValueTag::UInt8,
                        vec![def.tag as u8],
                    ));
                    let cardinality = if def.many {
                        CARDINALITY_MANY
                    } else {
                        CARDINALITY_ONE
                    };
                    datoms.push(assert(
                        e,
                        ATTR_CARDINALITY,
                        ValueTag::UInt8,
                        vec![cardinality],
                    ));
                    datoms.push(assert(
                        e,
                        ATTR_INDEXED,
                        ValueTag::UInt8,
                        vec![def.indexed_flags],
                    ));
                    if def.optional {
                        datoms.push(assert(e, ATTR_OPTIONAL, ValueTag::Null, Vec::new()));
                    }
                    if def.no_history {
                        datoms.push(assert(e, ATTR_NO_HISTORY, ValueTag::Null, Vec::new()));
                    }
                }
                Some(id) => {
                    let info = cache.get(id);
                    let wants_index = def.indexed_flags & INDEXED_FLAG == INDEXED_FLAG;
                    if info.is_indexed() != wants_index {
                        reindex.push((id, wants_index));
                        datoms.push(assert(
                            id as u64,
                            ATTR_INDEXED,
                            ValueTag::UInt8,
                            vec![def.indexed_flags],
                        ));
                    }
                    if info.tag != Some(def.tag as u8) {
                        return Err(Error::Invalid(format!(
                            "attribute {} changed its value type; write a manual migration",
                            def.symbol
                        )));
                    }
                }
            }
        }
        if datoms.is_empty() {
            return Ok(None);
        }
        let snapshot = self.snapshot()?;
        let mut moves = Vec::new();
        for &(id, add) in &reindex {
            let current = attribute_datoms_in(&snapshot.table, id, IndexType::AevtCurrent)?;
            let history = attribute_datoms_in(&snapshot.table, id, IndexType::AevtHistory)?;
            moves.push((add, current, history));
        }
        drop(snapshot);
        let result = self.transact_with(&datoms, |tx| {
            for (add, current, history) in &moves {
                for (list, index) in [
                    (current, IndexType::AvetCurrent),
                    (history, IndexType::AvetHistory),
                ] {
                    for d in list.iter() {
                        if *add {
                            tx.put(index, d)?;
                        } else {
                            tx.delete(index, d)?;
                        }
                    }
                }
            }
            Ok(())
        })?;
        self.refresh_attributes()?;
        Ok(Some(result))
    }
}

/// What [`Store::scan_update`]'s function decides for a key (`ScanResultType`).
pub enum ScanResult {
    /// Keep the key.
    None,
    /// Replace the key with the (possibly changed) prefix and this value.
    Update(Vec<u8>),
    /// Delete the key.
    Delete,
    /// Stop: nothing is changed and the scan returns an error.
    Abort,
}

/// An attribute as the app declares it (`IAttribute`).
#[derive(Clone, Debug)]
pub struct AttributeDefinition {
    /// `Namespace/Name`.
    pub symbol: String,
    pub tag: ValueTag,
    pub indexed_flags: u8,
    pub many: bool,
    pub no_history: bool,
    pub optional: bool,
}

/// Namespaces `SimpleMigration` leaves alone (0.28.2 spells the second one in the plural, so the transaction
/// attributes are migrated like any other).
const INTERNAL_NAMESPACES: [&str; 2] = [
    "NexusMods.MnemonicDB.DatomStore",
    "NexusMods.MnemonicDB.Transactions",
];

/// `Transaction.ExcisedDatoms`.
pub const EXCISED_DATOMS: &str = "NexusMods.MnemonicDB.Transaction/ExcisedDatoms";

/// An asserted datom with no transaction id (the store fills it in).
pub fn assert(e: u64, a: u16, tag: ValueTag, value: Vec<u8>) -> Datom {
    Datom::new(
        KeyPrefix::new(e, a, TX_MIN, false, tag, IndexType::None),
        value,
    )
}

/// A retraction of a value (the store fills in the transaction id).
pub fn retract(e: u64, a: u16, tag: ValueTag, value: Vec<u8>) -> Datom {
    Datom::new(
        KeyPrefix::new(e, a, TX_MIN, true, tag, IndexType::None),
        value,
    )
}

/// A read view of the store at one transaction.
pub struct Snapshot {
    pub(crate) table: ReadOnlyTable<GlobalKey, &'static [u8]>,
    /// The last transaction this view contains.
    pub tx_id: u64,
}

impl Snapshot {
    /// Datoms between two keys, both included, in [`global_compare`] order (`SliceDescriptor`). With `reverse`,
    /// `from` is the larger key and the datoms come from largest to smallest.
    pub fn slice(&self, from: &[u8], to: &[u8], reverse: bool) -> Result<Vec<Datom>> {
        let (low, high) = if reverse { (to, from) } else { (from, to) };
        if global_compare(low, high) == Ordering::Greater {
            return Ok(Vec::new());
        }
        let range = self.table.range(low..=high)?;
        let mut out = Vec::new();
        if reverse {
            for item in range.rev() {
                let (k, v) = item?;
                out.push(Datom::from_entry(k.value(), v.value()));
            }
        } else {
            for item in range {
                let (k, v) = item?;
                out.push(Datom::from_entry(k.value(), v.value()));
            }
        }
        Ok(out)
    }

    /// The current datoms of an entity, in attribute order (`EntityIdSlice`).
    pub fn entity(&self, e: u64) -> Result<Vec<Datom>> {
        entity_datoms(&self.table, e)
    }

    /// The datoms a transaction wrote, from the transaction log (`TxIdSlice`).
    pub fn transaction(&self, tx: u64) -> Result<Vec<Datom>> {
        let from = KeyPrefix::new(0, 0, tx, false, ValueTag::Null, IndexType::TxLog);
        let mut out = Vec::new();
        for item in self.table.range(&from.to_bytes()[..]..)? {
            let (k, v) = item?;
            let d = Datom::from_entry(k.value(), v.value());
            if d.prefix.index() != IndexType::TxLog || d.t() != tx {
                break;
            }
            out.push(d);
        }
        Ok(out)
    }

    /// The largest entity id in a partition, if it has any (`TryGetMaxIdInPartition`).
    pub fn max_id_in_partition(&self, partition: u8) -> Result<Option<u64>> {
        max_id_in_partition(&self.table, partition)
    }
}

fn entity_datoms<T: ReadableTable<GlobalKey, &'static [u8]>>(
    table: &T,
    e: u64,
) -> Result<Vec<Datom>> {
    entity_datoms_in(table, e, IndexType::EavtCurrent)
}

/// Every datom of an entity in an EAVT index (current or history).
pub(crate) fn entity_datoms_in<T: ReadableTable<GlobalKey, &'static [u8]>>(
    table: &T,
    e: u64,
    index: IndexType,
) -> Result<Vec<Datom>> {
    let start = KeyPrefix::new(e, 0, TX_MIN, false, ValueTag::Null, index).to_bytes();
    let mut out = Vec::new();
    for item in table.range(&start[..]..)? {
        let (key, extra) = item?;
        let p = KeyPrefix::read(key.value());
        if p.index() != index || p.e() != e {
            break;
        }
        out.push(Datom::from_entry(key.value(), extra.value()));
    }
    Ok(out)
}

/// Every datom of an attribute in an AEVT index (current or history).
pub(crate) fn attribute_datoms_in<T: ReadableTable<GlobalKey, &'static [u8]>>(
    table: &T,
    a: u16,
    index: IndexType,
) -> Result<Vec<Datom>> {
    let start = KeyPrefix::new(0, a, TX_MIN, false, ValueTag::Null, index).to_bytes();
    let mut out = Vec::new();
    for item in table.range(&start[..]..)? {
        let (key, extra) = item?;
        let p = KeyPrefix::read(key.value());
        if p.index() != index || p.a() != a {
            break;
        }
        out.push(Datom::from_entry(key.value(), extra.value()));
    }
    Ok(out)
}

fn max_id_in_partition<T: ReadableTable<GlobalKey, &'static [u8]>>(
    table: &T,
    partition: u8,
) -> Result<Option<u64>> {
    let mut best = None;
    for index in [IndexType::EavtCurrent, IndexType::EavtHistory] {
        let end = KeyPrefix::new(
            make_entity_id(partition, 0x0000_FFFF_FFFF_FFFF),
            u16::MAX,
            TX_MAX,
            true,
            ValueTag::Null,
            index,
        )
        .to_bytes();
        let mut end_key = end.to_vec();
        // Values sort after the prefix fields; a run of 0xFF bytes keeps this bound above every real value.
        end_key.extend_from_slice(&[0xFF; 64]);
        let start = KeyPrefix::new(
            make_entity_id(partition, 0),
            0,
            TX_MIN,
            false,
            ValueTag::Null,
            index,
        )
        .to_bytes();
        if let Some(item) = table.range(&start[..]..=&end_key[..])?.next_back() {
            let e = KeyPrefix::read(item?.0.value()).e();
            if partition_of(e) == partition {
                best = Some(best.map_or(e, |b: u64| b.max(e)));
            }
        }
    }
    Ok(best)
}

fn next_id<T: ReadableTable<GlobalKey, &'static [u8]>>(
    next_ids: &mut [u64; 256],
    table: &T,
    partition: u8,
) -> Result<u64> {
    let slot = &mut next_ids[partition as usize];
    if *slot == 0 {
        *slot = max_id_in_partition(table, partition)?.map_or(0, |e| e & 0x00FF_FFFF_FFFF_FFFF);
    }
    *slot += 1;
    Ok(make_entity_id(partition, *slot))
}

/// A unique attribute value, ordered by attribute and then by value as the store compares values.
#[derive(Debug, Clone)]
struct UniqueKey {
    a: u16,
    tag: u8,
    value: Vec<u8>,
}

impl PartialEq for UniqueKey {
    fn eq(&self, other: &Self) -> bool {
        self.cmp(other) == Ordering::Equal
    }
}
impl Eq for UniqueKey {}
impl PartialOrd for UniqueKey {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}
impl Ord for UniqueKey {
    fn cmp(&self, other: &Self) -> Ordering {
        self.a
            .cmp(&other.a)
            .then_with(|| compare_values(self.tag, &self.value, other.tag, &other.value))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum UniqueState {
    Asserted,
    Retracted,
    Violation,
}

pub(crate) struct TxWriter<'a, 't> {
    /// The store as it was before this transaction; every lookup reads it, as `DatomStore` reads its snapshot.
    before: &'a ReadOnlyTable<GlobalKey, &'static [u8]>,
    table: Table<'t, GlobalKey, &'static [u8]>,
    attrs: &'a AttributeCache,
    this_tx: u64,
    next_ids: &'a mut [u64; 256],
    remaps: HashMap<u64, u64>,
    entity_cache: HashMap<u64, Vec<Datom>>,
    unique: BTreeMap<UniqueKey, UniqueState>,
}

impl TxWriter<'_, '_> {
    /// The store as it was before this transaction.
    pub(crate) fn before(&self) -> &ReadOnlyTable<GlobalKey, &'static [u8]> {
        self.before
    }

    /// The attributes the transaction is checked against.
    pub(crate) fn attrs(&self) -> &AttributeCache {
        self.attrs
    }

    fn remap(&mut self, id: u64) -> Result<u64> {
        if partition_of(id) != PARTITION_TEMP {
            return Ok(id);
        }
        if let Some(&r) = self.remaps.get(&id) {
            return Ok(r);
        }
        let assigned = if id == make_entity_id(PARTITION_TEMP, 0) {
            self.this_tx
        } else {
            let partition = ((id >> 40) & 0xFF) as u8;
            next_id(self.next_ids, self.before, partition)?
        };
        self.remaps.insert(id, assigned);
        Ok(assigned)
    }

    fn remap_value(&mut self, tag: u8, value: &mut [u8]) -> Result<()> {
        if (tag == ValueTag::Reference as u8 || tag == ValueTag::Tuple3RefUShortUtf8I as u8)
            && value.len() >= 8
        {
            let id = u64::from_le_bytes(value[0..8].try_into().unwrap());
            let new = self.remap(id)?;
            value[0..8].copy_from_slice(&new.to_le_bytes());
        }
        Ok(())
    }

    fn put(&mut self, index: IndexType, d: &Datom) -> Result<()> {
        let key = d.with_index(index).to_key();
        self.table.insert(&key[..], d.extra())?;
        Ok(())
    }

    fn delete(&mut self, index: IndexType, d: &Datom) -> Result<()> {
        let key = d.with_index(index).to_key();
        self.table.remove(&key[..])?;
        Ok(())
    }

    /// Logs one datom (`DatomStore.LogDatom`). Returns the entity id it was written for.
    pub(crate) fn log_datom(&mut self, input: &Datom) -> Result<u64> {
        let old_e = input.e();
        let is_remapped = partition_of(old_e) == PARTITION_TEMP;
        let new_e = self.remap(old_e)?;
        let prefix = input
            .prefix
            .with_e(new_e)
            .with_t(self.this_tx)
            .with_index(IndexType::None);
        let mut value = input.value.clone();
        self.remap_value(prefix.tag_raw(), &mut value)?;
        let datom = Datom::new(prefix, value);
        let a = prefix.a();
        let info = self.attrs.get(a);

        if info.is_unique() {
            self.process_unique(&datom)?;
        }

        if prefix.is_retract() {
            self.process_retract(info, &datom)?;
            return Ok(new_e);
        }

        match self.previous_state(is_remapped, info, &datom)? {
            Previous::Duplicate => {}
            Previous::NotExists => self.process_assert(info, &datom)?,
            Previous::Exists(prev) => {
                let retraction = Datom::new(
                    prev.prefix.with_t(self.this_tx).with_retract(true),
                    prev.value.clone(),
                );
                self.process_retract(info, &retraction)?;
                self.process_assert(info, &datom)?;
            }
        }
        Ok(new_e)
    }

    fn process_unique(&mut self, d: &Datom) -> Result<()> {
        let key = UniqueKey {
            a: d.a(),
            tag: d.prefix.tag_raw(),
            value: d.value.clone(),
        };
        let retract = d.prefix.is_retract();
        match (self.unique.get(&key).copied(), retract) {
            (None, _) => {
                let existing = self.unique_owner(&key)?;
                let state = match existing {
                    Some(owner) if retract => {
                        if owner != d.e() {
                            return Err(Error::Invalid(
                                "retraction of a unique value held by another entity".into(),
                            ));
                        }
                        UniqueState::Retracted
                    }
                    Some(_) => UniqueState::Violation,
                    None => UniqueState::Asserted,
                };
                self.unique.insert(key, state);
            }
            (Some(UniqueState::Asserted), true) | (Some(UniqueState::Violation), true) => {
                self.unique.remove(&key);
            }
            (Some(UniqueState::Asserted), false) | (Some(UniqueState::Violation), false) => {
                return Err(Error::UniqueConstraint {
                    attribute: key.a,
                    value: key.value,
                })
            }
            (Some(UniqueState::Retracted), true) => {
                return Err(Error::Invalid("unique value retracted twice".into()));
            }
            (Some(UniqueState::Retracted), false) => {
                self.unique.insert(key, UniqueState::Asserted);
            }
        }
        Ok(())
    }

    /// The entity that holds a unique value before this transaction, from the current AVET index.
    fn unique_owner(&self, key: &UniqueKey) -> Result<Option<u64>> {
        let tag = ValueTag::from_u8(key.tag).unwrap_or(ValueTag::Null);
        let from = Datom::new(
            KeyPrefix::new(0, key.a, TX_MIN, false, tag, IndexType::AvetCurrent),
            key.value.clone(),
        );
        let to = Datom::new(
            KeyPrefix::new(u64::MAX, key.a, TX_MAX, false, tag, IndexType::AvetCurrent),
            key.value.clone(),
        );
        let (fk, tk) = (from.to_key(), to.to_key());
        let first = self.before.range(&fk[..]..=&tk[..])?.next();
        match first {
            Some(item) => Ok(Some(KeyPrefix::read(item?.0.value()).e())),
            None => Ok(None),
        }
    }

    fn check_unique(&self) -> Result<()> {
        for (key, state) in &self.unique {
            if *state == UniqueState::Violation {
                return Err(Error::UniqueConstraint {
                    attribute: key.a,
                    value: key.value.clone(),
                });
            }
        }
        Ok(())
    }

    /// Moves a value out of the current indexes (`ProcessRetract`). `retraction` carries this transaction's id.
    fn process_retract(&mut self, info: AttributeInfo, retraction: &Datom) -> Result<()> {
        let p = retraction.prefix;
        let low = Datom::new(
            p.with_t(TX_MIN)
                .with_retract(false)
                .with_index(IndexType::EavtCurrent),
            retraction.value.clone(),
        );
        let high = Datom::new(
            p.with_t(TX_MAX)
                .with_retract(false)
                .with_index(IndexType::EavtCurrent),
            retraction.value.clone(),
        );
        let (lk, hk) = (low.to_key(), high.to_key());
        let prev = match self.before.range(&lk[..]..=&hk[..])?.next() {
            Some(item) => {
                let (k, v) = item?;
                Datom::from_entry(k.value(), v.value())
            }
            None => return Ok(()),
        };
        self.delete(IndexType::EavtCurrent, &prev)?;
        self.delete(IndexType::AevtCurrent, &prev)?;
        if info.is_reference() {
            self.delete(IndexType::VaetCurrent, &prev)?;
        }
        if info.is_indexed() {
            self.delete(IndexType::AvetCurrent, &prev)?;
        }
        self.put(IndexType::TxLog, retraction)?;
        if info.no_history {
            return Ok(());
        }
        let mut indexes = vec![IndexType::EavtHistory, IndexType::AevtHistory];
        if info.is_reference() {
            indexes.push(IndexType::VaetHistory);
        }
        if info.is_indexed() {
            indexes.push(IndexType::AvetHistory);
        }
        for index in indexes {
            self.put(index, &prev)?;
            self.put(index, retraction)?;
        }
        Ok(())
    }

    fn process_assert(&mut self, info: AttributeInfo, d: &Datom) -> Result<()> {
        self.put(IndexType::TxLog, d)?;
        self.put(IndexType::EavtCurrent, d)?;
        self.put(IndexType::AevtCurrent, d)?;
        if info.is_reference() {
            self.put(IndexType::VaetCurrent, d)?;
        }
        if info.is_indexed() {
            self.put(IndexType::AvetCurrent, d)?;
        }
        Ok(())
    }

    fn previous_state(
        &mut self,
        is_remapped: bool,
        info: AttributeInfo,
        d: &Datom,
    ) -> Result<Previous> {
        if is_remapped {
            return Ok(Previous::NotExists);
        }
        let e = d.e();
        if !self.entity_cache.contains_key(&e) {
            let datoms = entity_datoms(self.before, e)?;
            self.entity_cache.insert(e, datoms);
        }
        let current = &self.entity_cache[&e];
        let a = d.a();
        let mut same_attr = current.iter().filter(|c| c.a() == a);
        let tag = d.prefix.tag_raw();
        if info.many {
            for c in same_attr {
                if compare_values(c.prefix.tag_raw(), &c.value, tag, &d.value) == Ordering::Equal {
                    return Ok(Previous::Duplicate);
                }
            }
            return Ok(Previous::NotExists);
        }
        match same_attr.next() {
            None => Ok(Previous::NotExists),
            Some(c)
                if compare_values(c.prefix.tag_raw(), &c.value, tag, &d.value)
                    == Ordering::Equal =>
            {
                Ok(Previous::Duplicate)
            }
            Some(c) => Ok(Previous::Exists(c.clone())),
        }
    }
}

enum Previous {
    Exists(Datom),
    NotExists,
    Duplicate,
}

const _: () = assert!(PREFIX_SIZE == 16);
