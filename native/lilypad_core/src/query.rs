//! The database's DuckDB table functions (`mdb_Datoms` and one `mdb_<Model>` per model), which the app's SQL
//! queries read the database through. Port of `QueryFunctions/DatomsTableFunction.cs` and
//! `ModelTableFunction.cs` of MnemonicDB 0.28.2.
//!
//! DuckDB itself stays in the .NET app (`NexusMods.HyperDuck`, with the `DuckDB.NativeBinaries` library). This
//! library does not link DuckDB: the app looks up the DuckDB C API functions listed in [`DUCKDB_SYMBOLS`] in the
//! DuckDB library it has loaded and hands their addresses to [`lp_query_engine_new`], so both sides use the same
//! DuckDB. [`lp_query_engine_register`] then registers the table functions on a DuckDB connection.
//!
//! The app tells the engine what to offer once, as JSON (see [`Config`]): the declared attributes, the models,
//! the names of the value tags and the function name prefix. It adds each database connection with
//! [`lp_query_engine_add_db`] under the id that the `Db` parameter of the functions names (`(tx << 16) | id`).
//!
//! Functions:
//! - `mdb_Datoms(A => 'Short/Name', History => bool, Db => ubigint, DbName => varchar)`: with `A`, the columns
//!   `E`, `V` (typed), `T`; without it, every datom of the entity partition as `E`, `A` (an enum of the declared
//!   attributes' short names), `V` (the raw value), `T`, `ValueTag`. `History` adds `IsRetract` and reads the
//!   history view.
//! - `mdb_<Model>(AsOf => ubigint, Db => ubigint, DbName => varchar)`: one row per entity holding the model's
//!   primary attribute, with `Id` and one column per attribute (a list for attributes with many values).
//!
//! Difference from 0.28.2: an attribute that a database does not hold yet reads as no values (0.28.2 failed the
//! query).

use crate::db::LpDb;
use crate::{guarded, slice, LpBuffer, LP_ERROR};
use lilypad_db::key::{
    IndexType, KeyPrefix, ValueTag, PARTITION_ENTITY, PARTITION_TRANSACTIONS, TX_MIN,
};
use lilypad_db::store::Snapshot;
use lilypad_db::view::{ReadCursor, ViewMode};
use serde::Deserialize;
use std::collections::HashMap;
use std::ffi::{c_char, c_void, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, OnceLock, RwLock};

type P = *mut c_void;
type Callback = Option<unsafe extern "C" fn(P)>;
type ScanCallback = Option<unsafe extern "C" fn(P, P)>;

macro_rules! duckdb_api {
    ($($name:ident : fn($($arg:ty),*) $(-> $ret:ty)?;)*) => {
        /// The DuckDB C API functions this module calls, looked up by the app.
        struct DuckApi {
            $($name: unsafe extern "C" fn($($arg),*) $(-> $ret)?,)*
        }

        /// The names of the DuckDB C API functions [`lp_query_engine_new`] needs, in the order it wants their
        /// addresses.
        pub const DUCKDB_SYMBOLS: &[&str] = &[$(stringify!($name)),*];

        impl DuckApi {
            unsafe fn load(addresses: &[*const c_void]) -> Result<DuckApi, String> {
                if addresses.len() != DUCKDB_SYMBOLS.len() {
                    return Err(format!(
                        "expected {} DuckDB functions, got {}",
                        DUCKDB_SYMBOLS.len(),
                        addresses.len()
                    ));
                }
                let mut it = addresses.iter().copied();
                Ok(DuckApi {
                    $($name: {
                        let address = it.next().unwrap();
                        if address.is_null() {
                            return Err(format!("DuckDB has no function {}", stringify!($name)));
                        }
                        std::mem::transmute::<*const c_void, unsafe extern "C" fn($($arg),*) $(-> $ret)?>(address)
                    },)*
                })
            }
        }
    };
}

duckdb_api! {
    duckdb_create_table_function: fn() -> P;
    duckdb_destroy_table_function: fn(*mut P);
    duckdb_table_function_set_name: fn(P, *const c_char);
    duckdb_table_function_add_named_parameter: fn(P, *const c_char, P);
    duckdb_table_function_set_extra_info: fn(P, P, Callback);
    duckdb_table_function_set_bind: fn(P, Callback);
    duckdb_table_function_set_init: fn(P, Callback);
    duckdb_table_function_set_function: fn(P, ScanCallback);
    duckdb_table_function_supports_projection_pushdown: fn(P, bool);
    duckdb_register_table_function: fn(P, P) -> i32;
    duckdb_bind_get_extra_info: fn(P) -> P;
    duckdb_bind_get_named_parameter: fn(P, *const c_char) -> P;
    duckdb_bind_add_result_column: fn(P, *const c_char, P);
    duckdb_bind_set_bind_data: fn(P, P, Callback);
    duckdb_bind_set_error: fn(P, *const c_char);
    duckdb_init_get_extra_info: fn(P) -> P;
    duckdb_init_get_bind_data: fn(P) -> P;
    duckdb_init_set_init_data: fn(P, P, Callback);
    duckdb_init_get_column_count: fn(P) -> u64;
    duckdb_init_get_column_index: fn(P, u64) -> u64;
    duckdb_init_set_max_threads: fn(P, u64);
    duckdb_init_set_error: fn(P, *const c_char);
    duckdb_function_get_extra_info: fn(P) -> P;
    duckdb_function_get_bind_data: fn(P) -> P;
    duckdb_function_get_init_data: fn(P) -> P;
    duckdb_function_set_error: fn(P, *const c_char);
    duckdb_data_chunk_get_vector: fn(P, u64) -> P;
    duckdb_data_chunk_set_size: fn(P, u64);
    duckdb_vector_get_data: fn(P) -> P;
    duckdb_vector_get_validity: fn(P) -> *mut u64;
    duckdb_vector_ensure_validity_writable: fn(P);
    duckdb_validity_set_row_validity: fn(*mut u64, u64, bool);
    duckdb_vector_assign_string_element_len: fn(P, u64, *const c_char, u64);
    duckdb_struct_vector_get_child: fn(P, u64) -> P;
    duckdb_list_vector_get_child: fn(P) -> P;
    duckdb_list_vector_reserve: fn(P, u64) -> i32;
    duckdb_list_vector_set_size: fn(P, u64) -> i32;
    duckdb_create_logical_type: fn(u32) -> P;
    duckdb_create_list_type: fn(P) -> P;
    duckdb_create_struct_type: fn(*mut P, *mut *const c_char, u64) -> P;
    duckdb_create_enum_type: fn(*mut *const c_char, u64) -> P;
    duckdb_enum_internal_type: fn(P) -> u32;
    duckdb_destroy_logical_type: fn(*mut P);
    duckdb_get_varchar: fn(P) -> *mut c_char;
    duckdb_get_uint64: fn(P) -> u64;
    duckdb_get_bool: fn(P) -> bool;
    duckdb_is_null_value: fn(P) -> bool;
    duckdb_destroy_value: fn(*mut P);
    duckdb_free: fn(P);
    duckdb_vector_size: fn() -> u64;
}

// DuckDB type ids (`DUCKDB_TYPE`).
const T_BOOLEAN: u32 = 1;
const T_TINYINT: u32 = 2;
const T_SMALLINT: u32 = 3;
const T_INTEGER: u32 = 4;
const T_BIGINT: u32 = 5;
const T_UTINYINT: u32 = 6;
const T_USMALLINT: u32 = 7;
const T_UINTEGER: u32 = 8;
const T_UBIGINT: u32 = 9;
const T_FLOAT: u32 = 10;
const T_DOUBLE: u32 = 11;
const T_HUGEINT: u32 = 16;
const T_VARCHAR: u32 = 17;
const T_BLOB: u32 = 18;
const T_TIMESTAMP_NS: u32 = 22;
const T_UHUGEINT: u32 = 32;

/// .NET ticks (100 ns since 0001-01-01) at the Unix epoch.
const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;

/// How the .NET side reads an attribute's value, where that changes its DuckDB type.
#[derive(Clone, Copy, Debug, Default, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum ValueKind {
    #[default]
    Plain,
    /// A `UInt8` read as a `bool`: a DuckDB `BOOLEAN`.
    Bool,
    /// An `Int64` of UTC ticks read as a `DateTimeOffset`: a DuckDB `TIMESTAMP_NS`.
    DateTime,
}

/// A declared attribute, as the .NET side defines it.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AttributeConfig {
    /// `Namespace/Name`, as stored in the database.
    pub symbol: String,
    /// The name `mdb_Datoms` knows it by (`IAttribute.ShortName`).
    pub short_name: String,
    /// The column name in a model's table (`Symbol.Name`).
    pub column: String,
    /// The value tag (`IAttribute.LowLevelType`).
    pub tag: u8,
    #[serde(default)]
    pub many: bool,
    #[serde(default)]
    pub kind: ValueKind,
    /// Whether the attribute is declared (a member of the `A` enum of `mdb_Datoms`, findable by short name), as
    /// opposed to only used by a model.
    #[serde(default = "declared_by_default")]
    pub declared: bool,
}

fn declared_by_default() -> bool {
    true
}

/// A model: a table with one row per entity holding the primary attribute.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModelConfig {
    pub name: String,
    /// Position of the primary attribute in [`Config::attributes`].
    pub primary: usize,
    /// Positions of the model's attributes in [`Config::attributes`], in column order.
    pub attributes: Vec<usize>,
}

/// What the engine offers, given once by the .NET side.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Config {
    /// Prefix of the function names (`mdb`).
    pub prefix: String,
    /// The attributes: the declared ones in id order (the members of the `A` enum of `mdb_Datoms`, after
    /// `UNKNOWN`), then any others the models use.
    pub attributes: Vec<AttributeConfig>,
    pub models: Vec<ModelConfig>,
    /// Names of the value tags by tag number: the members of the `ValueTag` enum.
    pub value_tags: Vec<String>,
}

struct DbEntry {
    name: String,
    db: *const LpDb,
}

/// The DuckDB functions, set by the first [`lp_query_engine_new`]. One DuckDB library is loaded per process.
static API: OnceLock<DuckApi> = OnceLock::new();

fn api() -> &'static DuckApi {
    API.get()
        .expect("the DuckDB functions are set before any function is registered")
}

/// The query engine: the configuration and the open databases.
pub struct Engine {
    config: Config,
    by_short_name: HashMap<String, usize>,
    enum_width: OnceLock<usize>,
    dbs: RwLock<HashMap<u16, DbEntry>>,
}

// SAFETY: the raw pointers are databases that the .NET side keeps open while they are added; `LpDb` itself is
// safe to use from several threads.
unsafe impl Send for Engine {}
unsafe impl Sync for Engine {}

/// Handle of an [`Engine`] held by the .NET side.
pub struct LpQueryEngine {
    engine: Arc<Engine>,
}

#[derive(Clone, Copy)]
enum FunctionKind {
    Datoms,
    Model(usize),
}

/// What DuckDB keeps for one registered function (its extra info).
struct FunctionData {
    engine: Arc<Engine>,
    kind: FunctionKind,
}

/// Which database a call reads and how.
struct Source {
    db: *const LpDb,
    /// The transaction to read as of; `None` for the latest.
    as_of: Option<u64>,
    history: bool,
}

impl Source {
    /// A snapshot and the view to read it through (`Connection.Db`, `AsOf` or `History`).
    fn open(&self) -> Result<(Arc<Snapshot>, Option<ViewMode>), String> {
        // SAFETY: the .NET side keeps an added database open.
        let db = unsafe { &*self.db };
        let snapshot = Arc::new(db.store().snapshot().map_err(|e| e.to_string())?);
        let view = if self.history {
            Some(ViewMode::History)
        } else {
            match self.as_of {
                Some(tx) if tx != snapshot.tx_id => Some(ViewMode::AsOf(tx)),
                _ => None,
            }
        };
        Ok((snapshot, view))
    }

    fn attribute_id(&self, symbol: &str) -> Option<u16> {
        // SAFETY: as in `open`.
        unsafe { &*self.db }.store().attributes().id_of(symbol)
    }
}

struct DatomsBind {
    source: Source,
    attribute: Option<usize>,
    offered: usize,
}

struct ModelBind {
    source: Source,
    primary: Option<u16>,
    offered: usize,
}

struct DatomsScan {
    cursor: ReadCursor,
    /// For the whole-partition scan: the enum member of each database attribute id.
    attr_members: Vec<u16>,
    attribute: u16,
    started: bool,
    done: bool,
}

struct DatomsInit {
    columns: Vec<Option<usize>>,
    scan: Mutex<DatomsScan>,
}

struct ModelInit {
    columns: Vec<usize>,
    snapshot: Arc<Snapshot>,
    view: Option<ViewMode>,
    attribute_ids: Vec<Option<u16>>,
    ids: Vec<u64>,
    chunk: usize,
    next: AtomicUsize,
}

fn cstring(s: &str) -> CString {
    CString::new(s.replace('\0', "")).unwrap()
}

impl Engine {
    fn type_of(&self, tag: u8, kind: ValueKind) -> Result<P, String> {
        let api = api();
        let simple = |t: u32| unsafe { (api.duckdb_create_logical_type)(t) };
        let Some(vt) = ValueTag::from_u8(tag) else {
            return Err(format!("unknown value tag {tag}"));
        };
        Ok(match vt {
            ValueTag::Null => simple(T_BOOLEAN),
            ValueTag::UInt8 if kind == ValueKind::Bool => simple(T_BOOLEAN),
            // .NET maps `byte` to DuckDB's TINYINT (HyperDuck's `LogicalType.From<byte>`).
            ValueTag::UInt8 => simple(T_TINYINT),
            ValueTag::UInt16 => simple(T_USMALLINT),
            ValueTag::UInt32 => simple(T_UINTEGER),
            ValueTag::UInt64 | ValueTag::Reference => simple(T_UBIGINT),
            ValueTag::UInt128 => simple(T_UHUGEINT),
            ValueTag::Int16 => simple(T_SMALLINT),
            ValueTag::Int32 => simple(T_INTEGER),
            ValueTag::Int64 if kind == ValueKind::DateTime => simple(T_TIMESTAMP_NS),
            ValueTag::Int64 => simple(T_BIGINT),
            ValueTag::Int128 => simple(T_HUGEINT),
            ValueTag::Float32 => simple(T_FLOAT),
            ValueTag::Float64 => simple(T_DOUBLE),
            ValueTag::Ascii | ValueTag::Utf8 | ValueTag::Utf8Insensitive => simple(T_VARCHAR),
            ValueTag::Blob | ValueTag::HashedBlob => simple(T_BLOB),
            ValueTag::Tuple3RefUShortUtf8I => self.struct_type(&[
                ("Item1", T_UBIGINT),
                ("Item2", T_USMALLINT),
                ("Item3", T_VARCHAR),
            ]),
            ValueTag::Tuple2UShortUtf8I => {
                self.struct_type(&[("Item1", T_USMALLINT), ("Item2", T_VARCHAR)])
            }
        })
    }

    fn struct_type(&self, members: &[(&str, u32)]) -> P {
        let api = api();
        let names: Vec<CString> = members.iter().map(|(n, _)| cstring(n)).collect();
        let mut name_ptrs: Vec<*const c_char> = names.iter().map(|n| n.as_ptr()).collect();
        let mut types: Vec<P> = members
            .iter()
            .map(|(_, t)| unsafe { (api.duckdb_create_logical_type)(*t) })
            .collect();
        let result = unsafe {
            (api.duckdb_create_struct_type)(
                types.as_mut_ptr(),
                name_ptrs.as_mut_ptr(),
                members.len() as u64,
            )
        };
        for t in &mut types {
            unsafe { (api.duckdb_destroy_logical_type)(t) };
        }
        result
    }

    fn enum_type(&self, names: &[String]) -> P {
        let names: Vec<CString> = names.iter().map(|n| cstring(n)).collect();
        let mut ptrs: Vec<*const c_char> = names.iter().map(|n| n.as_ptr()).collect();
        unsafe { (api().duckdb_create_enum_type)(ptrs.as_mut_ptr(), ptrs.len() as u64) }
    }

    fn attribute_enum_names(&self) -> Vec<String> {
        std::iter::once("UNKNOWN".to_string())
            .chain(
                self.config
                    .attributes
                    .iter()
                    .filter(|a| a.declared)
                    .map(|a| a.short_name.clone()),
            )
            .collect()
    }

    /// Bytes per value of the attribute enum, as DuckDB stores it.
    fn attribute_enum_width(&self) -> usize {
        *self.enum_width.get_or_init(|| unsafe {
            let mut ty = self.enum_type(&self.attribute_enum_names());
            let internal = (api().duckdb_enum_internal_type)(ty);
            (api().duckdb_destroy_logical_type)(&mut ty);
            if internal == T_UTINYINT {
                1
            } else if internal == T_USMALLINT {
                2
            } else {
                4
            }
        })
    }

    fn named_param(&self, info: P, name: &str) -> Option<P> {
        let name = cstring(name);
        let value = unsafe { (api().duckdb_bind_get_named_parameter)(info, name.as_ptr()) };
        if value.is_null() {
            return None;
        }
        if unsafe { (api().duckdb_is_null_value)(value) } {
            let mut v = value;
            unsafe { (api().duckdb_destroy_value)(&mut v) };
            return None;
        }
        Some(value)
    }

    fn param_u64(&self, info: P, name: &str) -> Option<u64> {
        self.named_param(info, name).map(|mut v| unsafe {
            let x = (api().duckdb_get_uint64)(v);
            (api().duckdb_destroy_value)(&mut v);
            x
        })
    }

    fn param_bool(&self, info: P, name: &str) -> Option<bool> {
        self.named_param(info, name).map(|mut v| unsafe {
            let x = (api().duckdb_get_bool)(v);
            (api().duckdb_destroy_value)(&mut v);
            x
        })
    }

    fn param_string(&self, info: P, name: &str) -> Option<String> {
        self.named_param(info, name).map(|mut v| unsafe {
            let s = (api().duckdb_get_varchar)(v);
            let out = CStr::from_ptr(s).to_string_lossy().into_owned();
            (api().duckdb_free)(s as P);
            (api().duckdb_destroy_value)(&mut v);
            out
        })
    }

    /// The database a call names: by `Db` (`(tx << 16) | id`, read as of that transaction), by `DbName`, or the
    /// one named `default`.
    fn source(&self, info: P) -> Result<Source, String> {
        let dbs = self.dbs.read().unwrap();
        if let Some(packed) = self.param_u64(info, "Db") {
            let id = (packed & 0xFFFF) as u16;
            let tx = make_tx_id(packed >> 16);
            let entry = dbs
                .get(&id)
                .ok_or_else(|| format!("No database with id {id}"))?;
            return Ok(Source {
                db: entry.db,
                as_of: Some(tx),
                history: false,
            });
        }
        let name = self
            .param_string(info, "DbName")
            .unwrap_or_else(|| "default".to_string());
        let entry = dbs
            .values()
            .find(|e| e.name.eq_ignore_ascii_case(&name))
            .ok_or_else(|| format!("No database named {name}"))?;
        Ok(Source {
            db: entry.db,
            as_of: None,
            history: false,
        })
    }

    fn add_column(&self, info: P, name: &str, mut ty: P) {
        let name = cstring(name);
        unsafe {
            (api().duckdb_bind_add_result_column)(info, name.as_ptr(), ty);
            (api().duckdb_destroy_logical_type)(&mut ty);
        }
    }

    fn bind_datoms(&self, info: P) -> Result<DatomsBind, String> {
        let mut source = self.source(info)?;
        // As of the latest transaction unless `Db` named one; `History` reads every transaction.
        if source.as_of == Some(TX_MIN) {
            source.as_of = None;
        }
        source.history = self.param_bool(info, "History").unwrap_or(false);
        let attribute = match self.param_string(info, "A") {
            Some(name) => Some(
                *self
                    .by_short_name
                    .get(&name)
                    .ok_or_else(|| format!("Attribute '{name}' not found"))?,
            ),
            None => None,
        };
        let simple = |t: u32| unsafe { (api().duckdb_create_logical_type)(t) };
        let mut offered = 0;
        if let Some(a) = attribute {
            let attr = &self.config.attributes[a];
            self.add_column(info, "E", simple(T_UBIGINT));
            self.add_column(info, "V", self.type_of(attr.tag, attr.kind)?);
            self.add_column(info, "T", simple(T_UBIGINT));
            offered += 3;
        } else {
            self.add_column(info, "E", simple(T_UBIGINT));
            self.add_column(info, "A", self.enum_type(&self.attribute_enum_names()));
            self.add_column(info, "V", simple(T_BLOB));
            self.add_column(info, "T", simple(T_UBIGINT));
            self.add_column(info, "ValueTag", self.enum_type(&self.config.value_tags));
            offered += 5;
        }
        if source.history {
            self.add_column(info, "IsRetract", simple(T_BOOLEAN));
            offered += 1;
        }
        Ok(DatomsBind {
            source,
            attribute,
            offered,
        })
    }

    fn bind_model(&self, info: P, model: usize) -> Result<ModelBind, String> {
        let m = &self.config.models[model];
        let simple = |t: u32| unsafe { (api().duckdb_create_logical_type)(t) };
        self.add_column(info, "Id", simple(T_UBIGINT));
        for &a in &m.attributes {
            let attr = &self.config.attributes[a];
            let ty = self.type_of(attr.tag, attr.kind)?;
            let ty = if attr.many {
                let mut inner = ty;
                let list = unsafe { (api().duckdb_create_list_type)(inner) };
                unsafe { (api().duckdb_destroy_logical_type)(&mut inner) };
                list
            } else {
                ty
            };
            self.add_column(info, &attr.column, ty);
        }
        let mut source = self.source(info)?;
        if let Some(tx) = self.param_u64(info, "AsOf") {
            source.as_of = Some(tx);
        }
        // An as-of of 0 (or the smallest transaction id) means the latest.
        if matches!(source.as_of, Some(0)) || source.as_of == Some(TX_MIN) {
            source.as_of = None;
        }
        let primary = source.attribute_id(&self.config.attributes[m.primary].symbol);
        Ok(ModelBind {
            source,
            primary,
            offered: m.attributes.len() + 1,
        })
    }
}

fn make_tx_id(value: u64) -> u64 {
    ((PARTITION_TRANSACTIONS as u64) << 56) | (value & 0x00FF_FFFF_FFFF_FFFF)
}

fn aevt_start(attribute: u16, e: u64) -> Vec<u8> {
    KeyPrefix::new(
        e,
        attribute,
        TX_MIN,
        false,
        ValueTag::Null,
        IndexType::AevtCurrent,
    )
    .to_bytes()
    .to_vec()
}

/// Whether a key is in `index`: in its current variant, or in either variant when reading a view (which merges
/// the two).
fn in_index(cursor: &ReadCursor, index: IndexType) -> bool {
    let i = KeyPrefix::read(cursor.key()).index();
    match cursor {
        ReadCursor::Current(_) => i == index,
        ReadCursor::View(_) => i.current_variant() == index,
    }
}

fn in_attribute(cursor: &ReadCursor, attribute: u16) -> bool {
    cursor.valid()
        && in_index(cursor, IndexType::AevtCurrent)
        && KeyPrefix::read(cursor.key()).a() == attribute
}

fn in_entity_partition(cursor: &ReadCursor) -> bool {
    cursor.valid()
        && in_index(cursor, IndexType::EavtCurrent)
        && (KeyPrefix::read(cursor.key()).e() >> 56) as u8 == PARTITION_ENTITY
}

/// The value bytes of the datom under a cursor (the whole value, also of a hashed blob).
fn value_of(cursor: &ReadCursor) -> Vec<u8> {
    let mut v = cursor.key()[lilypad_db::key::PREFIX_SIZE..].to_vec();
    v.extend_from_slice(cursor.extra());
    v
}

/// Writes rows into one DuckDB vector.
struct VectorWriter {
    api: &'static DuckApi,
    vector: P,
}

impl VectorWriter {
    fn data<T>(&self) -> *mut T {
        unsafe { (api().duckdb_vector_get_data)(self.vector) as *mut T }
    }

    fn set<T: Copy>(&self, row: usize, value: T) {
        unsafe { *self.data::<T>().add(row) = value }
    }

    fn set_valid(&self, row: usize, valid: bool) {
        unsafe {
            (api().duckdb_vector_ensure_validity_writable)(self.vector);
            let mask = (api().duckdb_vector_get_validity)(self.vector);
            (api().duckdb_validity_set_row_validity)(mask, row as u64, valid);
        }
    }

    fn string(&self, row: usize, bytes: &[u8]) {
        unsafe {
            (api().duckdb_vector_assign_string_element_len)(
                self.vector,
                row as u64,
                bytes.as_ptr() as *const c_char,
                bytes.len() as u64,
            )
        }
    }

    fn child(&self, index: u64) -> VectorWriter {
        VectorWriter {
            api: self.api,
            vector: unsafe { (api().duckdb_struct_vector_get_child)(self.vector, index) },
        }
    }
}

fn read<T: Copy, const N: usize>(v: &[u8], f: fn([u8; N]) -> T) -> Result<T, String> {
    v.get(..N)
        .map(|b| f(b.try_into().unwrap()))
        .ok_or_else(|| "a stored value is shorter than its type".to_string())
}

/// Writes one value of `tag` at `row` of `w` (a scalar or a struct vector).
fn write_value(
    w: &VectorWriter,
    row: usize,
    tag: ValueTag,
    kind: ValueKind,
    v: &[u8],
) -> Result<(), String> {
    match tag {
        ValueTag::UInt8 => w.set(row, read(v, u8::from_le_bytes)?),
        ValueTag::UInt16 => w.set(row, read(v, u16::from_le_bytes)?),
        ValueTag::UInt32 => w.set(row, read(v, u32::from_le_bytes)?),
        ValueTag::UInt64 | ValueTag::Reference => w.set(row, read(v, u64::from_le_bytes)?),
        ValueTag::UInt128 => w.set(row, read(v, u128::from_le_bytes)?),
        ValueTag::Int16 => w.set(row, read(v, i16::from_le_bytes)?),
        ValueTag::Int32 => w.set(row, read(v, i32::from_le_bytes)?),
        ValueTag::Int64 if kind == ValueKind::DateTime => {
            // TIMESTAMP_NS: nanoseconds since the Unix epoch, from UTC ticks since 0001-01-01.
            let ticks = read(v, i64::from_le_bytes)?;
            w.set(row, (ticks - UNIX_EPOCH_TICKS) * 100)
        }
        ValueTag::Int64 => w.set(row, read(v, i64::from_le_bytes)?),
        ValueTag::Int128 => w.set(row, read(v, i128::from_le_bytes)?),
        ValueTag::Float32 => w.set(row, read(v, f32::from_le_bytes)?),
        ValueTag::Float64 => w.set(row, read(v, f64::from_le_bytes)?),
        ValueTag::Ascii | ValueTag::Utf8 | ValueTag::Utf8Insensitive => w.string(row, v),
        ValueTag::Tuple2UShortUtf8I => {
            w.child(0).set(row, read(v, u16::from_le_bytes)?);
            w.child(1).string(row, v.get(2..).unwrap_or(&[]));
        }
        ValueTag::Tuple3RefUShortUtf8I => {
            w.child(0).set(row, read(v, u64::from_le_bytes)?);
            w.child(1)
                .set(row, read(&v[v.len().min(8)..], u16::from_le_bytes)?);
            w.child(2).string(row, v.get(10..).unwrap_or(&[]));
        }
        other => return Err(format!("Not implemented for {other:?}")),
    }
    Ok(())
}

impl DatomsScan {
    fn new(engine: &Engine, bind: &DatomsBind) -> Result<DatomsScan, String> {
        let (snapshot, view) = bind.source.open()?;
        let mut cursor = ReadCursor::open(snapshot, view);
        let mut attribute = 0;
        let mut attr_members = Vec::new();
        match bind.attribute {
            Some(a) => {
                // An attribute the database does not hold yet has no datoms.
                attribute = bind
                    .source
                    .attribute_id(&engine.config.attributes[a].symbol)
                    .unwrap_or(u16::MAX);
                cursor
                    .seek(&aevt_start(attribute, 0))
                    .map_err(|e| e.to_string())?;
            }
            None => {
                let members = engine.config.attributes.iter().filter(|a| a.declared);
                for (n, attr) in members.enumerate() {
                    if let Some(id) = bind.source.attribute_id(&attr.symbol) {
                        let id = id as usize;
                        if attr_members.len() <= id {
                            attr_members.resize(id + 1, 0);
                        }
                        attr_members[id] = (n + 1) as u16;
                    }
                }
                let from = KeyPrefix::new(
                    (PARTITION_ENTITY as u64) << 56,
                    0,
                    TX_MIN,
                    false,
                    ValueTag::Null,
                    IndexType::EavtCurrent,
                );
                cursor.seek(&from.to_bytes()).map_err(|e| e.to_string())?;
            }
        }
        Ok(DatomsScan {
            cursor,
            attr_members,
            attribute,
            started: false,
            done: false,
        })
    }
}

unsafe fn datoms_scan(
    engine: &Engine,
    bind: &DatomsBind,
    init: &DatomsInit,
    chunk: P,
) -> Result<(), String> {
    let api = api();
    let capacity = (api.duckdb_vector_size)() as usize;
    let vector = |column: usize| -> Option<VectorWriter> {
        init.columns
            .get(column)
            .copied()
            .flatten()
            .map(|engine_col| VectorWriter {
                api,
                vector: (api.duckdb_data_chunk_get_vector)(chunk, engine_col as u64),
            })
    };
    let mut scan = init.scan.lock().unwrap();
    let mut rows = 0;
    if !scan.done {
        let single = bind.attribute.map(|a| &engine.config.attributes[a]);
        let (e_col, v_col, t_col) = (
            vector(0),
            vector(if single.is_some() { 1 } else { 2 }),
            vector(if single.is_some() { 2 } else { 3 }),
        );
        let a_col = if single.is_none() { vector(1) } else { None };
        let tag_col = if single.is_none() { vector(4) } else { None };
        let retract_col = if bind.source.history {
            vector(if single.is_some() { 3 } else { 5 })
        } else {
            None
        };
        let width = engine.attribute_enum_width();
        while rows < capacity {
            if scan.started {
                scan.cursor.move_next().map_err(|e| e.to_string())?;
            }
            scan.started = true;
            let inside = match single {
                Some(_) => in_attribute(&scan.cursor, scan.attribute),
                None => in_entity_partition(&scan.cursor),
            };
            if !inside {
                scan.done = true;
                break;
            }
            let p = KeyPrefix::read(scan.cursor.key());
            if let Some(w) = &e_col {
                w.set(rows, p.e());
            }
            if let Some(w) = &t_col {
                w.set(rows, p.t());
            }
            if let Some(w) = &retract_col {
                w.set(rows, p.is_retract() as u8);
            }
            match single {
                Some(attr) => {
                    if let Some(w) = &v_col {
                        let tag = ValueTag::from_u8(attr.tag)
                            .ok_or_else(|| format!("unknown value tag {}", attr.tag))?;
                        write_value(w, rows, tag, attr.kind, &value_of(&scan.cursor))?;
                    }
                }
                None => {
                    if let Some(w) = &a_col {
                        let member = scan.attr_members.get(p.a() as usize).copied().unwrap_or(0);
                        match width {
                            1 => w.set(rows, member as u8),
                            2 => w.set(rows, member),
                            _ => w.set(rows, member as u32),
                        }
                    }
                    if let Some(w) = &v_col {
                        w.string(rows, &value_of(&scan.cursor));
                    }
                    if let Some(w) = &tag_col {
                        w.set(rows, p.tag_raw());
                    }
                }
            }
            rows += 1;
        }
    }
    (api.duckdb_data_chunk_set_size)(chunk, rows as u64);
    Ok(())
}

impl ModelInit {
    fn new(
        engine: &Engine,
        bind: &ModelBind,
        model: usize,
        columns: Vec<usize>,
    ) -> Result<ModelInit, String> {
        let (snapshot, view) = bind.source.open()?;
        let chunk = unsafe { (api().duckdb_vector_size)() } as usize;
        let mut ids = Vec::new();
        if let Some(primary) = bind.primary {
            let mut cursor = ReadCursor::open(snapshot.clone(), view);
            let mut on = cursor
                .seek(&aevt_start(primary, 0))
                .map_err(|e| e.to_string())?;
            while on && in_attribute(&cursor, primary) {
                ids.push(KeyPrefix::read(cursor.key()).e());
                on = cursor.move_next().map_err(|e| e.to_string())?;
            }
        }
        let m = &engine.config.models[model];
        let attribute_ids = m
            .attributes
            .iter()
            .map(|&a| {
                bind.source
                    .attribute_id(&engine.config.attributes[a].symbol)
            })
            .collect();
        Ok(ModelInit {
            columns,
            snapshot,
            view,
            attribute_ids,
            ids,
            chunk,
            next: AtomicUsize::new(0),
        })
    }
}

/// Moves `cursor` to the first datom of `attribute` at or after entity `e`; true if it is on `e`
/// (`LightweightDatomSegment.FastForwardTo`).
fn fast_forward(
    cursor: &mut ReadCursor,
    attribute: u16,
    e: u64,
    on: &mut bool,
) -> Result<bool, String> {
    while *on && in_attribute(cursor, attribute) && KeyPrefix::read(cursor.key()).e() < e {
        *on = cursor.move_next().map_err(|x| x.to_string())?;
    }
    Ok(*on && in_attribute(cursor, attribute) && KeyPrefix::read(cursor.key()).e() == e)
}

unsafe fn model_scan(
    engine: &Engine,
    model: usize,
    init: &ModelInit,
    chunk: P,
) -> Result<(), String> {
    let api = api();
    let index = init.next.fetch_add(1, Ordering::SeqCst);
    let start = index * init.chunk;
    if start >= init.ids.len() {
        (api.duckdb_data_chunk_set_size)(chunk, 0);
        return Ok(());
    }
    let ids = &init.ids[start..(start + init.chunk).min(init.ids.len())];
    let m = &engine.config.models[model];
    for (engine_col, &fn_col) in init.columns.iter().enumerate() {
        let w = VectorWriter {
            api,
            vector: (api.duckdb_data_chunk_get_vector)(chunk, engine_col as u64),
        };
        if fn_col == 0 {
            for (row, id) in ids.iter().enumerate() {
                w.set(row, *id);
            }
            continue;
        }
        let attr = &engine.config.attributes[m.attributes[fn_col - 1]];
        let tag =
            ValueTag::from_u8(attr.tag).ok_or_else(|| format!("unknown value tag {}", attr.tag))?;
        let Some(attribute) = init.attribute_ids[fn_col - 1] else {
            write_missing(&w, ids.len(), tag, attr.many);
            continue;
        };
        let mut cursor = ReadCursor::open(init.snapshot.clone(), init.view);
        let mut on = cursor
            .seek(&aevt_start(attribute, ids[0]))
            .map_err(|e| e.to_string())?;
        if attr.many {
            write_list_column(&w, ids, tag, attr.kind, &mut cursor, attribute, &mut on)?;
            continue;
        }
        for (row, &id) in ids.iter().enumerate() {
            let found = fast_forward(&mut cursor, attribute, id, &mut on)?;
            if tag == ValueTag::Null {
                w.set(row, found as u8);
                continue;
            }
            if found {
                write_value(&w, row, tag, attr.kind, &value_of(&cursor))?;
                w.set_valid(row, true);
            } else {
                w.set_valid(row, false);
            }
        }
    }
    (api.duckdb_data_chunk_set_size)(chunk, ids.len() as u64);
    Ok(())
}

/// A column of an attribute the database does not hold yet.
fn write_missing(w: &VectorWriter, rows: usize, tag: ValueTag, many: bool) {
    for row in 0..rows {
        if many {
            w.set(row, [0u64, 0u64]);
        } else if tag == ValueTag::Null {
            w.set(row, 0u8);
        } else {
            w.set_valid(row, false);
        }
    }
    if many {
        unsafe { (w.api.duckdb_list_vector_set_size)(w.vector, 0) };
    }
}

/// A list column: every value of each row's entity (`ListWriter`). A row without values gets an empty list.
fn write_list_column(
    w: &VectorWriter,
    ids: &[u64],
    tag: ValueTag,
    kind: ValueKind,
    cursor: &mut ReadCursor,
    attribute: u16,
    on: &mut bool,
) -> Result<(), String> {
    let api = w.api;
    let mut values: Vec<Vec<u8>> = Vec::new();
    let mut entries: Vec<[u64; 2]> = Vec::with_capacity(ids.len());
    for &id in ids {
        let offset = values.len() as u64;
        if fast_forward(cursor, attribute, id, on)? {
            while *on && in_attribute(cursor, attribute) && KeyPrefix::read(cursor.key()).e() == id
            {
                values.push(value_of(cursor));
                *on = cursor.move_next().map_err(|e| e.to_string())?;
            }
        }
        entries.push([offset, values.len() as u64 - offset]);
    }
    unsafe {
        (api.duckdb_list_vector_reserve)(w.vector, values.len() as u64);
        (api.duckdb_list_vector_set_size)(w.vector, values.len() as u64);
    }
    for (row, entry) in entries.iter().enumerate() {
        w.set(row, *entry);
    }
    let child = VectorWriter {
        api,
        vector: unsafe { (api.duckdb_list_vector_get_child)(w.vector) },
    };
    for (n, v) in values.iter().enumerate() {
        write_value(&child, n, tag, kind, v)?;
    }
    Ok(())
}

// --- DuckDB callbacks ---

fn message(panic: Box<dyn std::any::Any + Send>) -> String {
    panic
        .downcast_ref::<&str>()
        .map(|s| s.to_string())
        .or_else(|| panic.downcast_ref::<String>().cloned())
        .unwrap_or_else(|| "native code panicked".to_string())
}

fn run(body: impl FnOnce() -> Result<(), String>) -> Result<(), String> {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(r) => r,
        Err(p) => Err(message(p)),
    }
}

unsafe extern "C" fn drop_function_data(p: P) {
    drop(Box::from_raw(p as *mut FunctionData));
}

unsafe extern "C" fn drop_datoms_bind(p: P) {
    drop(Box::from_raw(p as *mut DatomsBind));
}

unsafe extern "C" fn drop_model_bind(p: P) {
    drop(Box::from_raw(p as *mut ModelBind));
}

unsafe extern "C" fn drop_datoms_init(p: P) {
    drop(Box::from_raw(p as *mut DatomsInit));
}

unsafe extern "C" fn drop_model_init(p: P) {
    drop(Box::from_raw(p as *mut ModelInit));
}

unsafe extern "C" fn bind(info: P) {
    let api = api();
    let data = function_data(api.duckdb_bind_get_extra_info, info);
    let engine = &data.engine;
    let result = run(|| {
        match data.kind {
            FunctionKind::Datoms => {
                let b = engine.bind_datoms(info)?;
                (api.duckdb_bind_set_bind_data)(
                    info,
                    Box::into_raw(Box::new(b)) as P,
                    Some(drop_datoms_bind),
                );
            }
            FunctionKind::Model(m) => {
                let b = engine.bind_model(info, m)?;
                (api.duckdb_bind_set_bind_data)(
                    info,
                    Box::into_raw(Box::new(b)) as P,
                    Some(drop_model_bind),
                );
            }
        }
        Ok(())
    });
    if let Err(e) = result {
        let e = cstring(&e);
        (api.duckdb_bind_set_error)(info, e.as_ptr());
    }
}

unsafe fn function_data(get: unsafe extern "C" fn(P) -> P, info: P) -> &'static FunctionData {
    &*(get(info) as *const FunctionData)
}

fn columns(info: P, offered: usize) -> Vec<(usize, usize)> {
    let count = unsafe { (api().duckdb_init_get_column_count)(info) };
    (0..count)
        .filter_map(|i| {
            let fn_col = unsafe { (api().duckdb_init_get_column_index)(info, i) } as usize;
            (fn_col < offered).then_some((i as usize, fn_col))
        })
        .collect()
}

unsafe extern "C" fn init(info: P) {
    let api = api();
    let data = function_data(api.duckdb_init_get_extra_info, info);
    let engine = &data.engine;
    let result = run(|| {
        let bind_data = (api.duckdb_init_get_bind_data)(info);
        match data.kind {
            FunctionKind::Datoms => {
                let b = &*(bind_data as *const DatomsBind);
                let mut by_fn = vec![None; b.offered];
                for (engine_col, fn_col) in columns(info, b.offered) {
                    by_fn[fn_col] = Some(engine_col);
                }
                let state = DatomsInit {
                    columns: by_fn,
                    scan: Mutex::new(DatomsScan::new(engine, b)?),
                };
                (api.duckdb_init_set_init_data)(
                    info,
                    Box::into_raw(Box::new(state)) as P,
                    Some(drop_datoms_init),
                );
            }
            FunctionKind::Model(m) => {
                let b = &*(bind_data as *const ModelBind);
                let cols: Vec<usize> = columns(info, b.offered)
                    .into_iter()
                    .map(|(_, f)| f)
                    .collect();
                let state = ModelInit::new(engine, b, m, cols)?;
                let chunks = state.ids.len().div_ceil(state.chunk.max(1)).max(1);
                (api.duckdb_init_set_max_threads)(info, chunks as u64);
                (api.duckdb_init_set_init_data)(
                    info,
                    Box::into_raw(Box::new(state)) as P,
                    Some(drop_model_init),
                );
            }
        }
        Ok(())
    });
    if let Err(e) = result {
        let e = cstring(&e);
        (api.duckdb_init_set_error)(info, e.as_ptr());
    }
}

unsafe extern "C" fn scan(info: P, chunk: P) {
    let api = api();
    let data = function_data(api.duckdb_function_get_extra_info, info);
    let engine = &data.engine;
    let result = run(|| {
        let bind_data = (api.duckdb_function_get_bind_data)(info);
        let init_data = (api.duckdb_function_get_init_data)(info);
        match data.kind {
            FunctionKind::Datoms => datoms_scan(
                engine,
                &*(bind_data as *const DatomsBind),
                &*(init_data as *const DatomsInit),
                chunk,
            ),
            FunctionKind::Model(m) => {
                model_scan(engine, m, &*(init_data as *const ModelInit), chunk)
            }
        }
    });
    if let Err(e) = result {
        (api.duckdb_data_chunk_set_size)(chunk, 0);
        let e = cstring(&e);
        (api.duckdb_function_set_error)(info, e.as_ptr());
    }
}

fn register_function(
    engine: &Arc<Engine>,
    connection: P,
    name: &str,
    kind: FunctionKind,
) -> Result<(), String> {
    let api = api();
    unsafe {
        let mut f = (api.duckdb_create_table_function)();
        let cname = cstring(name);
        (api.duckdb_table_function_set_name)(f, cname.as_ptr());
        let params: &[(&str, u32)] = match kind {
            FunctionKind::Datoms => &[
                ("A", T_VARCHAR),
                ("History", T_BOOLEAN),
                ("Db", T_UBIGINT),
                ("DbName", T_VARCHAR),
            ],
            FunctionKind::Model(_) => &[
                ("AsOf", T_UBIGINT),
                ("Db", T_UBIGINT),
                ("DbName", T_VARCHAR),
            ],
        };
        for (pname, ty) in params {
            let pname = cstring(pname);
            let mut t = (api.duckdb_create_logical_type)(*ty);
            (api.duckdb_table_function_add_named_parameter)(f, pname.as_ptr(), t);
            (api.duckdb_destroy_logical_type)(&mut t);
        }
        let data = Box::into_raw(Box::new(FunctionData {
            engine: engine.clone(),
            kind,
        }));
        (api.duckdb_table_function_set_extra_info)(f, data as P, Some(drop_function_data));
        (api.duckdb_table_function_set_bind)(f, Some(bind));
        (api.duckdb_table_function_set_init)(f, Some(init));
        (api.duckdb_table_function_set_function)(f, Some(scan));
        (api.duckdb_table_function_supports_projection_pushdown)(f, true);
        let state = (api.duckdb_register_table_function)(connection, f);
        (api.duckdb_destroy_table_function)(&mut f);
        if state != 0 {
            return Err(format!("Failed to register table function `{name}`"));
        }
    }
    Ok(())
}

// --- C ABI ---

/// Writes the names of the DuckDB C API functions the engine needs, one per line, in the order
/// [`lp_query_engine_new`] wants their addresses.
///
/// # Safety
/// `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_query_duckdb_symbols(out: *mut LpBuffer) -> i32 {
    guarded(out, || Ok(DUCKDB_SYMBOLS.join("\n").into_bytes()))
}

/// Makes a query engine from the addresses of the DuckDB functions [`lp_query_duckdb_symbols`] names and its
/// configuration (JSON, see [`Config`]), and writes its handle to `out_engine`.
///
/// # Safety
/// `functions` must point to `count` addresses; `config` to `config_len` bytes; `out_engine` and `out` must be
/// writable.
#[no_mangle]
pub unsafe extern "C" fn lp_query_engine_new(
    functions: *const *const c_void,
    count: usize,
    config: *const u8,
    config_len: usize,
    out_engine: *mut *mut LpQueryEngine,
    out: *mut LpBuffer,
) -> i32 {
    let functions = std::slice::from_raw_parts(functions, count);
    let config = slice(config, config_len);
    let out_engine = out_engine as usize;
    guarded(out, move || {
        new_engine(functions, config, out_engine).map_err(|e| (LP_ERROR, e))
    })
}

unsafe fn new_engine(
    functions: &[*const c_void],
    config: &[u8],
    out_engine: usize,
) -> Result<Vec<u8>, String> {
    {
        let api = DuckApi::load(functions)?;
        let _ = API.set(api);
        let config: Config = serde_json::from_slice(config).map_err(|e| e.to_string())?;
        for m in &config.models {
            if m.primary >= config.attributes.len()
                || m.attributes.iter().any(|&a| a >= config.attributes.len())
            {
                return Err(format!(
                    "model {} names an attribute that is not declared",
                    m.name
                ));
            }
        }
        let by_short_name = config
            .attributes
            .iter()
            .enumerate()
            .filter(|(_, a)| a.declared)
            .map(|(i, a)| (a.short_name.clone(), i))
            .collect();
        let engine = Arc::new(Engine {
            config,
            by_short_name,
            enum_width: OnceLock::new(),
            dbs: RwLock::new(HashMap::new()),
        });
        *(out_engine as *mut *mut LpQueryEngine) =
            Box::into_raw(Box::new(LpQueryEngine { engine }));
        Ok(Vec::new())
    }
}

/// Registers `mdb_Datoms` and the model functions on a DuckDB connection (`duckdb_connection`).
///
/// # Safety
/// `engine` must be live; `connection` must be an open DuckDB connection of the library whose functions the engine
/// was given; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_query_engine_register(
    engine: *const LpQueryEngine,
    connection: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let engine = (*engine).engine.clone();
    let connection = connection as usize;
    guarded(out, move || {
        register_all(&engine, connection as P).map_err(|e| (LP_ERROR, e))?;
        Ok(Vec::new())
    })
}

fn register_all(engine: &Arc<Engine>, connection: P) -> Result<(), String> {
    {
        let prefix = engine.config.prefix.clone();
        register_function(
            engine,
            connection,
            &format!("{prefix}_Datoms"),
            FunctionKind::Datoms,
        )?;
        for (i, m) in engine.config.models.iter().enumerate() {
            register_function(
                engine,
                connection,
                &format!("{prefix}_{}", m.name),
                FunctionKind::Model(i),
            )?;
        }
        Ok(())
    }
}

/// Makes a database readable by the functions under `id` and the UTF-8 `name`. The database must stay open until
/// [`lp_query_engine_remove_db`].
///
/// # Safety
/// `engine` must be live; `name` must point to `name_len` bytes; `db` must be an open database.
#[no_mangle]
pub unsafe extern "C" fn lp_query_engine_add_db(
    engine: *const LpQueryEngine,
    id: u16,
    name: *const u8,
    name_len: usize,
    db: *const LpDb,
) {
    let name = String::from_utf8_lossy(slice(name, name_len)).into_owned();
    let engine = &*engine;
    engine
        .engine
        .dbs
        .write()
        .unwrap()
        .insert(id, DbEntry { name, db });
}

/// Stops the functions from reading the database added under `id`.
///
/// # Safety
/// `engine` must be live.
#[no_mangle]
pub unsafe extern "C" fn lp_query_engine_remove_db(engine: *const LpQueryEngine, id: u16) {
    let engine = &*engine;
    engine.engine.dbs.write().unwrap().remove(&id);
}

/// Frees the .NET side's handle of an engine. Registered functions keep their own.
///
/// # Safety
/// `engine` must come from [`lp_query_engine_new`] and must not be freed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_query_engine_free(engine: *mut LpQueryEngine) {
    if !engine.is_null() {
        drop(Box::from_raw(engine));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn shared_across_threads<T: Send + Sync>() {}
    fn moved_across_threads<T: Send>() {}

    #[test]
    fn scan_state_can_be_used_from_duckdb_threads() {
        // DuckDB may call a scan from any of its threads, and a model scan from several at once.
        shared_across_threads::<Snapshot>();
        moved_across_threads::<ReadCursor>();
    }

    #[test]
    fn configuration_reads_the_dotnet_json() {
        let json = br#"{"prefix":"mdb","valueTags":["Null","UInt8"],
            "attributes":[{"symbol":"NexusMods.Test/Name","shortName":"Test/Name","column":"Name","tag":13},
                          {"symbol":"NexusMods.Test/On","shortName":"Test/On","column":"On","tag":1,"kind":"bool","many":true}],
            "models":[{"name":"Test","primary":0,"attributes":[0,1]}]}"#;
        let c: Config = serde_json::from_slice(json).unwrap();
        assert_eq!(c.attributes[1].kind, ValueKind::Bool);
        assert!(c.attributes[1].many);
        assert_eq!(c.models[0].attributes, vec![0, 1]);
    }
}
