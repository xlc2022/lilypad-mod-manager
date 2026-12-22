//! Planning the import of a `.lpd` setup file: which records to write, with which values.
//!
//! The manifest holds every record of the exported loadout as raw database values, with record ids of the exporting
//! machine. [`plan`] turns them into values ready for this machine's database:
//!
//! - Attributes are matched by name with this machine's attributes; ones this version doesn't know, or whose value
//!   type changed, are skipped with a warning.
//! - Every record id inside a value is translated. Ids of records written by the same import are left as
//!   placeholders ([`RefSlot`]) for the .NET side, which only knows the new ids once it opens the transaction. Ids of
//!   records that already exist here (library items, the game installation, a re-linked Nexus Mods collection) are
//!   written directly.
//! - Records outside the loadout that its records point to ([`Manifest::related_records`], such as a mod's page on
//!   Nexus Mods) are written too, unless this machine has its own, which the .NET side passes as an existing record.
//! - A part of a record (an attribute namespace) that points at something that does not exist here is dropped, e.g.
//!   the link from a collection to its Nexus Mods page. A Nexus Mods collection that loses that link becomes an
//!   editable local collection ([`PlannedRecord::make_editable`]). Losing the link of a mod or of a collection shared
//!   from the app, which files before format version 4 don't carry, gives a warning.
//! - Load orders are planned separately: the .NET side writes them through the game's load order manager after the
//!   loadout exists.
//! - On Windows, file paths Windows doesn't accept (a Linux setup can hold `ArchiveXL.log?`) are renamed, with a
//!   warning per file ([`windows_renames`]). Applying the loadout would otherwise fail when it creates those files.
//! - Files in a location the game doesn't have are left out, with a warning: older versions of the app kept the saves
//!   and settings of some games in the loadout. Applying the loadout would otherwise fail.
//!
//! Writing to the database, downloading mods and running the load order manager stay in .NET.

use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};

use base64::engine::general_purpose::STANDARD as BASE64;
use base64::Engine;
use serde::{Deserialize, Deserializer, Serialize, Serializer};

use crate::fingerprint::ScanError;

/// Value tags that hold a record id in their first 8 bytes (little endian). Matches MnemonicDB's `ValueTag`.
const TAG_REFERENCE: u8 = 17;
const TAG_TUPLE3_REF_USHORT_UTF8I: u8 = 64;

/// Bytes serialized as base64, like .NET's `byte[]` in System.Text.Json.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct Bytes(pub Vec<u8>);

impl<'de> Deserialize<'de> for Bytes {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let text = String::deserialize(deserializer)?;
        BASE64
            .decode(text.as_bytes())
            .map(Bytes)
            .map_err(serde::de::Error::custom)
    }
}

impl Serialize for Bytes {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&BASE64.encode(&self.0))
    }
}

// ---- The parts of the manifest this module reads (written by `LoadoutExporter` in .NET). ----

#[derive(Debug, Clone, Deserialize)]
pub struct ManifestAttribute {
    pub name: String,
    pub tag: u8,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ManifestDatom {
    pub a: usize,
    pub v: Bytes,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ManifestEntity {
    pub id: u64,
    pub datoms: Vec<ManifestDatom>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ManifestLibraryItem {
    pub id: u64,
    #[serde(default)]
    pub entities: Option<Vec<ManifestEntity>>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ManifestRelatedRecord {
    pub entity: ManifestEntity,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub format_version: i32,
    pub loadout_entity: u64,
    pub attributes: Vec<ManifestAttribute>,
    pub entities: Vec<ManifestEntity>,
    #[serde(default)]
    pub library_items: Vec<ManifestLibraryItem>,
    /// Since format version 4.
    #[serde(default)]
    pub related_records: Vec<ManifestRelatedRecord>,
}

// ---- Request ----

/// An attribute of this machine's database.
#[derive(Debug, Clone, Deserialize)]
pub struct LocalAttribute {
    pub name: String,
    pub id: u16,
    pub tag: u8,
}

/// A record the setup points to that already exists here: `from` (exporting machine) is `to` here.
#[derive(Debug, Clone, Copy, Deserialize)]
pub struct ExternalId {
    pub from: u64,
    pub to: u64,
}

/// Names of the attributes this module treats specially. They come from the .NET attribute definitions, so the
/// names live in one place.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SpecialAttributes {
    /// `SortOrder.ParentEntity`: the owner of a load order, stored as a number (record id + kind), not a reference.
    pub sort_order_parent: String,
    /// `SortOrder.SortOrderTypeId`: the kind of load order (a GUID).
    pub sort_order_type: String,
    /// `SortOrderItem.ParentSortOrder`: the load order an item belongs to.
    pub sort_order_item_parent: String,
    /// `LoadoutFile.Hash`: the contents of a file of the loadout.
    pub file_hash: String,
    /// `CollectionGroup.IsReadOnly`.
    pub collection_read_only: String,
    /// The namespace of `NexusCollectionLoadoutGroup`.
    pub nexus_collection_namespace: String,
    /// Loadout attributes the .NET side sets fresh for this machine.
    pub set_on_import: Vec<String>,
    /// `LoadoutItemWithTargetPath.TargetPath`: where a file goes in the game folder.
    pub target_path: String,
    /// The namespace of `NexusModsLibraryItem`: a library item's link to its file on Nexus Mods.
    pub nexus_library_item_namespace: String,
    /// `LibraryItem.Name`.
    pub library_item_name: String,
    /// The namespace of `ManagedCollectionLoadoutGroup`: the link of a collection shared from the app.
    pub shared_collection_namespace: String,
    /// `LoadoutItem.Name`.
    pub loadout_item_name: String,
}

/// What to plan.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlanRequest {
    /// `manifest.json`, as JSON text.
    pub manifest: String,
    /// The format version this build reads.
    pub format_version: i32,
    /// This machine's attributes. Only names the manifest uses matter; others are ignored.
    pub attributes: Vec<LocalAttribute>,
    /// Library items stored in the setup that must be created (their records are written with the loadout).
    pub embedded_library_items: Vec<u64>,
    /// Records that already exist here.
    pub external: Vec<ExternalId>,
    pub special: SpecialAttributes,
    /// This machine runs Windows: file paths must only hold characters Windows allows in a file name.
    pub windows_file_names: bool,
    /// The location ids this machine's installation of the game has. Files in other locations are left out.
    pub known_locations: Vec<u16>,
}

// ---- Result ----

/// A record id inside a value that the .NET side fills in: the 8 bytes at `offset` become the new id of the
/// setup's record `id`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub struct RefSlot {
    pub offset: usize,
    pub id: u64,
}

/// One value to write.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct PlannedDatom {
    /// This machine's attribute id.
    pub a: u16,
    pub tag: u8,
    /// The value, with ids of existing records already translated.
    pub v: Bytes,
    /// Ids of records written by this import, to fill in.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub refs: Vec<RefSlot>,
}

/// One record to write.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlannedRecord {
    /// The record's id in the setup.
    pub id: u64,
    pub datoms: Vec<PlannedDatom>,
    /// The record was a Nexus Mods collection that lost its link; write it as an editable local collection.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub make_editable: bool,
}

/// A load order of the setup.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlannedLoadOrder {
    /// The load order's id in the setup.
    pub id: u64,
    /// The kind of load order: the 16 bytes of its GUID.
    pub type_id: Bytes,
    /// The owner's id in the setup (the loadout or a collection).
    pub owner: u64,
    /// 0 = the loadout, 1 = a collection.
    pub owner_kind: u64,
    /// The order's items. Their `refs` may name the load order itself, other items of it, or a record.
    pub items: Vec<PlannedRecord>,
}

/// The result of [`plan`].
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    /// Records written in one transaction: the loadout, its mods and files, rules, embedded library items.
    pub records: Vec<PlannedRecord>,
    pub load_orders: Vec<PlannedLoadOrder>,
    /// Every distinct file content (xxHash3) the loadout's files need.
    pub file_hashes: Vec<u64>,
    pub warnings: Vec<String>,
}

/// What [`check_version`] checks.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VersionRequest {
    /// `manifest.json`, as JSON text.
    pub manifest: String,
    /// The format version this build reads.
    pub format_version: i32,
}

/// Checks that this build can read the manifest's format version. The messages are shown to the user.
pub fn check_version(manifest_json: &str, expected: i32) -> Result<(), ScanError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Header {
        format_version: i32,
    }
    let header: Header = serde_json::from_str(manifest_json)
        .map_err(|_| ScanError::Invalid("The setup file's manifest is damaged.".into()))?;
    version_error(header.format_version, expected)
}

/// The oldest format version this build converts. Setups from this version on must stay readable.
const OLDEST_FORMAT_VERSION: i32 = 3;

fn version_error(found: i32, expected: i32) -> Result<(), ScanError> {
    if found > expected {
        return Err(ScanError::Invalid(format!(
            "This setup file was made by a newer version of Lilypad Mod Manager (format {found}). Update the app to import it."
        )));
    }
    if found < OLDEST_FORMAT_VERSION {
        return Err(ScanError::Invalid(format!(
            "This setup file was made by an early test version of Lilypad Mod Manager (format {found}). Export it again with this version."
        )));
    }
    Ok(())
}

/// Plans the import. See the module documentation.
pub fn plan(request: &PlanRequest) -> Result<Plan, ScanError> {
    let manifest: Manifest = serde_json::from_str(&request.manifest)
        .map_err(|_| ScanError::Invalid("The setup file's manifest is damaged.".into()))?;
    version_error(manifest.format_version, request.format_version)?;

    let mut result = Plan::default();
    let attributes = map_attributes(&manifest, &request.attributes, &mut result.warnings);
    let special = &request.special;
    let index_of = |name: &str| manifest.attributes.iter().position(|a| a.name == name);
    let sort_order_parent = index_of(&special.sort_order_parent);
    let sort_order_type = index_of(&special.sort_order_type);
    let sort_order_item_parent = index_of(&special.sort_order_item_parent);
    let file_hash = index_of(&special.file_hash);
    let any_target_path = index_of(&special.target_path);
    let target_path = any_target_path.filter(|_| request.windows_file_names);

    let has = |entity: &ManifestEntity, index: Option<usize>| {
        index.is_some_and(|i| entity.datoms.iter().any(|d| d.a == i))
    };

    // Split the records: load orders and their items are written later, through the load order manager.
    let mut records: Vec<&ManifestEntity> = Vec::new();
    let mut sort_orders: Vec<&ManifestEntity> = Vec::new();
    let mut sort_order_items: Vec<&ManifestEntity> = Vec::new();
    let mut left_out: HashSet<u64> = HashSet::new();
    for entity in &manifest.entities {
        if in_unknown_location(entity, any_target_path, request)? {
            left_out.insert(entity.id);
        } else if has(entity, sort_order_parent) {
            sort_orders.push(entity);
        } else if has(entity, sort_order_item_parent) {
            sort_order_items.push(entity);
        } else {
            records.push(entity);
        }
    }

    let external: HashMap<u64, u64> = request.external.iter().map(|e| (e.from, e.to)).collect();
    if !left_out.is_empty() {
        result.warnings.push(format!(
            "Left out {} file(s) in folders Lilypad doesn't manage for this game, such as its saves and settings.",
            left_out.len()
        ));
    }

    let embedded: HashSet<u64> = request.embedded_library_items.iter().copied().collect();
    for item in &manifest.library_items {
        if embedded.contains(&item.id) {
            records.extend(item.entities.iter().flatten());
        }
    }
    add_related_records(&manifest, &external, &mut records);

    let target_paths: Vec<&[u8]> = records
        .iter()
        .flat_map(|e| e.datoms.iter())
        .filter(|d| Some(d.a) == any_target_path)
        .map(|d| d.v.0.as_slice())
        .collect();
    refuse_outside_paths(&target_paths)?;
    let renames = if request.windows_file_names {
        windows_renames(&target_paths, &mut result.warnings)?
    } else {
        WindowsRenames::new()
    };

    let set_on_import: HashSet<&str> = special.set_on_import.iter().map(String::as_str).collect();
    let context = Context {
        manifest: &manifest,
        attributes: &attributes,
        external: &external,
        sort_order_parent,
        target_path,
        renames: &renames,
        collection_read_only: &special.collection_read_only,
        nexus_collection_namespace: &special.nexus_collection_namespace,
    };

    // Step 1: the loadout and everything in it.
    let record_ids: HashSet<u64> = records.iter().map(|e| e.id).collect();
    for entity in &records {
        let skip =
            |name: &str| entity.id == manifest.loadout_entity && set_on_import.contains(name);
        let planned = context.plan_entity(entity, &|id| record_ids.contains(&id), &skip)?;
        result.records.push(planned);
    }
    context.warn_about_lost_links(&records, &record_ids, special, &mut result.warnings);

    // Step 2: load orders.
    for sort_order in &sort_orders {
        let type_id = sort_order_type
            .and_then(|i| sort_order.datoms.iter().find(|d| d.a == i))
            .filter(|d| d.v.0.len() == 16);
        let parent = sort_order_parent
            .and_then(|i| sort_order.datoms.iter().find(|d| d.a == i))
            .filter(|d| d.v.0.len() == 16);
        let (Some(type_id), Some(parent)) = (type_id, parent) else {
            continue;
        };

        let owner = read_u64(&parent.v.0, 0);
        let owner_kind = read_u64(&parent.v.0, 8);
        if !record_ids.contains(&owner) {
            continue;
        }

        let items: Vec<&ManifestEntity> = sort_order_items
            .iter()
            .copied()
            .filter(|item| {
                item.datoms.iter().any(|d| {
                    Some(d.a) == sort_order_item_parent
                        && d.v.0.len() >= 8
                        && read_u64(&d.v.0, 0) == sort_order.id
                })
            })
            .collect();
        let item_ids: HashSet<u64> = items.iter().map(|e| e.id).collect();
        let resolvable =
            |id: u64| id == sort_order.id || item_ids.contains(&id) || record_ids.contains(&id);

        let mut planned_items = Vec::with_capacity(items.len());
        for item in &items {
            planned_items.push(context.plan_entity(item, &resolvable, &|_| false)?);
        }
        result.load_orders.push(PlannedLoadOrder {
            id: sort_order.id,
            type_id: type_id.v.clone(),
            owner,
            owner_kind,
            items: planned_items,
        });
    }

    // Every file content the loadout needs.
    if let Some(file_hash) = file_hash {
        let hashes: BTreeSet<u64> = manifest
            .entities
            .iter()
            .filter(|e| !left_out.contains(&e.id))
            .flat_map(|e| e.datoms.iter())
            .filter(|d| d.a == file_hash && d.v.0.len() == 8)
            .map(|d| read_u64(&d.v.0, 0))
            .collect();
        result.file_hashes = hashes.into_iter().collect();
    }

    Ok(result)
}

/// Adds the related records that the records to write point to, and the ones those point to in turn. Ones that exist
/// here already are not written.
fn add_related_records<'a>(
    manifest: &'a Manifest,
    external: &HashMap<u64, u64>,
    records: &mut Vec<&'a ManifestEntity>,
) {
    let mut related: HashMap<u64, &ManifestEntity> = manifest
        .related_records
        .iter()
        .map(|r| (r.entity.id, &r.entity))
        .filter(|(id, _)| !external.contains_key(id))
        .collect();

    let mut next = 0;
    while next < records.len() {
        for datom in &records[next].datoms {
            let is_reference = manifest
                .attributes
                .get(datom.a)
                .is_some_and(|a| a.tag == TAG_REFERENCE);
            if is_reference && datom.v.0.len() >= 8 {
                records.extend(related.remove(&read_u64(&datom.v.0, 0)));
            }
        }
        next += 1;
    }
}

/// Whether this is a file in a location the game doesn't have on this machine.
fn in_unknown_location(
    entity: &ManifestEntity,
    target_path: Option<usize>,
    request: &PlanRequest,
) -> Result<bool, ScanError> {
    let Some(value) = entity.datoms.iter().find(|d| Some(d.a) == target_path) else {
        return Ok(false);
    };
    let (location, _) = split_target_path(&value.v.0)?;
    Ok(!request
        .known_locations
        .contains(&u16::from_le_bytes(location)))
}

struct Context<'a> {
    manifest: &'a Manifest,
    /// This machine's attribute for each manifest attribute, if it can be written.
    attributes: &'a [Option<LocalAttribute>],
    external: &'a HashMap<u64, u64>,
    sort_order_parent: Option<usize>,
    /// The manifest index of `TargetPath` when paths must be valid Windows file names, else `None`.
    target_path: Option<usize>,
    /// New paths of the files Windows doesn't accept.
    renames: &'a WindowsRenames,
    collection_read_only: &'a str,
    nexus_collection_namespace: &'a str,
}

impl Context<'_> {
    /// Plans one record. `in_import(id)` says whether a record id is written by the same import.
    fn plan_entity(
        &self,
        entity: &ManifestEntity,
        in_import: &dyn Fn(u64) -> bool,
        skip: &dyn Fn(&str) -> bool,
    ) -> Result<PlannedRecord, ScanError> {
        let dropped = self.dropped_parts(entity, in_import);
        let was_nexus_collection = dropped.contains(self.nexus_collection_namespace);
        let mut datoms = Vec::with_capacity(entity.datoms.len());
        for datom in &entity.datoms {
            let Some(local) = self.local(datom.a) else {
                continue;
            };
            let name = self.manifest.attributes[datom.a].name.as_str();
            if dropped.contains(namespace_of(name)) || skip(name) {
                continue;
            }
            if was_nexus_collection && name == self.collection_read_only {
                continue;
            }

            let mut value = datom.v.0.clone();
            let mut refs = Vec::new();
            for offset in self.ref_positions(datom.a, &datom.v.0) {
                let id = read_u64(&value, offset);
                if in_import(id) {
                    refs.push(RefSlot { offset, id });
                } else if let Some(to) = self.external.get(&id) {
                    value[offset..offset + 8].copy_from_slice(&to.to_le_bytes());
                }
            }
            if Some(datom.a) == self.target_path {
                let (location, path) = split_target_path(&value)?;
                if let Some(renamed) = self.renames.get(&(location, path.to_lowercase())) {
                    value.truncate(TARGET_PATH_PREFIX);
                    value.extend_from_slice(renamed.as_bytes());
                }
            }

            datoms.push(PlannedDatom {
                a: local.id,
                tag: local.tag,
                v: Bytes(value),
                refs,
            });
        }

        Ok(PlannedRecord {
            id: entity.id,
            datoms,
            make_editable: was_nexus_collection,
        })
    }

    /// The parts of a record (attribute namespaces) that point at something that doesn't exist here.
    fn dropped_parts(
        &self,
        entity: &ManifestEntity,
        in_import: &dyn Fn(u64) -> bool,
    ) -> HashSet<&str> {
        let mut dropped = HashSet::new();
        for datom in &entity.datoms {
            if self.local(datom.a).is_none() {
                continue;
            }
            let unresolved = self
                .ref_positions(datom.a, &datom.v.0)
                .into_iter()
                .any(|offset| {
                    let id = read_u64(&datom.v.0, offset);
                    !in_import(id) && !self.external.contains_key(&id)
                });
            if unresolved {
                dropped.insert(namespace_of(&self.manifest.attributes[datom.a].name));
            }
        }
        dropped
    }

    /// Tells the user which mods and shared collections lose their link to Nexus Mods.
    fn warn_about_lost_links(
        &self,
        records: &[&ManifestEntity],
        record_ids: &HashSet<u64>,
        special: &SpecialAttributes,
        warnings: &mut Vec<String>,
    ) {
        let name_of = |entity: &ManifestEntity, attribute: &str| {
            entity
                .datoms
                .iter()
                .find(|d| {
                    self.manifest
                        .attributes
                        .get(d.a)
                        .is_some_and(|a| a.name == attribute)
                })
                .map(|d| String::from_utf8_lossy(&d.v.0).into_owned())
                .unwrap_or_default()
        };

        let mut mods = Vec::new();
        for entity in records {
            let dropped = self.dropped_parts(entity, &|id| record_ids.contains(&id));
            if dropped.contains(special.nexus_library_item_namespace.as_str()) {
                mods.push(name_of(entity, &special.library_item_name));
            }
            if dropped.contains(special.shared_collection_namespace.as_str()) {
                warnings.push(format!(
                    "The collection `{}` lost the link to its page on Nexus Mods, because this setup file doesn't hold it. Sharing it from here creates a new page.",
                    name_of(entity, &special.loadout_item_name)
                ));
            }
        }

        if !mods.is_empty() {
            warnings.push(format!(
                "These mods lost their link to Nexus Mods, because this setup file doesn't hold it, so Lilypad can't check them for updates: {}. Export the setup again with this version to keep the links.",
                mods.join(", ")
            ));
        }
    }

    fn local(&self, index: usize) -> Option<&LocalAttribute> {
        self.attributes.get(index).and_then(Option::as_ref)
    }

    /// Byte offsets of the record ids inside a value.
    fn ref_positions(&self, index: usize, value: &[u8]) -> Vec<usize> {
        let attribute = &self.manifest.attributes[index];
        // The owner of a load order is a number (record id in the low 8 bytes, kind above), not a reference.
        if Some(index) == self.sort_order_parent {
            return if value.len() == 16 { vec![0] } else { vec![] };
        }
        match attribute.tag {
            TAG_REFERENCE | TAG_TUPLE3_REF_USHORT_UTF8I if value.len() >= 8 => vec![0],
            _ => vec![],
        }
    }
}

fn map_attributes(
    manifest: &Manifest,
    local: &[LocalAttribute],
    warnings: &mut Vec<String>,
) -> Vec<Option<LocalAttribute>> {
    let by_name: HashMap<&str, &LocalAttribute> =
        local.iter().map(|a| (a.name.as_str(), a)).collect();
    manifest
        .attributes
        .iter()
        .map(|attribute| match by_name.get(attribute.name.as_str()) {
            None => {
                warnings.push(format!(
                    "Skipped `{}`: this version of the app doesn't know it.",
                    attribute.name
                ));
                None
            }
            Some(here) if here.tag != attribute.tag => {
                warnings.push(format!(
                    "Skipped `{}`: its type changed between app versions.",
                    attribute.name
                ));
                None
            }
            Some(here) => Some((*here).clone()),
        })
        .collect()
}

/// Bytes before the path in a `TargetPath` value: the record id (8) and the location id (2).
const TARGET_PATH_PREFIX: usize = 10;

/// Whether Windows refuses `c` in a file name. `/` separates the folders of a game path and stays.
fn refused_by_windows(c: char) -> bool {
    matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*') || (c as u32) < 0x20
}

/// Whether Windows keeps this file name (without its extension) for a device.
fn reserved_by_windows(stem: &str) -> bool {
    let stem = stem.trim_end_matches(' ').to_ascii_uppercase();
    if matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL") {
        return true;
    }
    ["COM", "LPT"].iter().any(|device| {
        stem.strip_prefix(device)
            .is_some_and(|n| matches!(n.as_bytes(), [b'1'..=b'9']))
    })
}

/// A file or folder name Windows accepts: characters it refuses, and dots and spaces at the end (which it drops),
/// become `_`; a device name such as `aux` gets a `_` behind it.
fn windows_name(name: &str) -> String {
    let kept = name.trim_end_matches(['.', ' ']).len();
    let mut result: String = name
        .char_indices()
        .map(|(i, c)| {
            if i >= kept || refused_by_windows(c) {
                '_'
            } else {
                c
            }
        })
        .collect();
    let stem = result.find('.').unwrap_or(result.len());
    if reserved_by_windows(&result[..stem]) {
        result.insert(stem, '_');
    }
    result
}

/// Splits a `TargetPath` value into the location id and the path.
fn split_target_path(value: &[u8]) -> Result<([u8; 2], &str), ScanError> {
    let damaged = || ScanError::Invalid("The setup file's manifest is damaged.".into());
    if value.len() < TARGET_PATH_PREFIX {
        return Err(damaged());
    }
    let path = std::str::from_utf8(&value[TARGET_PATH_PREFIX..]).map_err(|_| damaged())?;
    Ok(([value[8], value[9]], path))
}

/// A setup file can come from anyone, so none of its files may go outside the game folder.
fn refuse_outside_paths(values: &[&[u8]]) -> Result<(), ScanError> {
    for value in values {
        let (_, path) = split_target_path(value)?;
        let leads_out = path.starts_with('/')
            || path
                .split(['/', '\\'])
                .any(|name| matches!(name, "." | "..") || name.contains('\0'));
        if leads_out {
            return Err(ScanError::Invalid(format!(
                "Nothing was imported: the setup file has a file with the path `{path}`, which isn't inside the game folder."
            )));
        }
    }
    Ok(())
}

/// The new paths of files whose name Windows doesn't accept, by location and lowercase original path.
type WindowsRenames = HashMap<([u8; 2], String), String>;

/// Decides the new path of every file whose path Windows doesn't accept, with a warning for each.
///
/// Paths are compared like Windows does, ignoring case. The same path in several records (one mod overriding
/// another) gets the same new path. Different paths never end up the same: a new path that is taken gets a number.
fn windows_renames(
    values: &[&[u8]],
    warnings: &mut Vec<String>,
) -> Result<WindowsRenames, ScanError> {
    let mut taken = HashSet::new();
    // Sorted, so the same setup always gets the same names.
    let mut refused: BTreeMap<([u8; 2], String), (&str, String)> = BTreeMap::new();
    for value in values {
        let (location, path) = split_target_path(value)?;
        let accepted = path
            .split('/')
            .map(windows_name)
            .collect::<Vec<_>>()
            .join("/");
        let key = (location, path.to_lowercase());
        if accepted == path {
            taken.insert(key);
        } else {
            refused.entry(key).or_insert((path, accepted));
        }
    }

    let mut renames = WindowsRenames::new();
    for (key, (path, accepted)) in refused {
        let mut renamed = accepted.clone();
        let mut number = 2;
        while !taken.insert((key.0, renamed.to_lowercase())) {
            renamed = numbered(&accepted, number);
            number += 1;
        }
        warnings.push(format!(
            "Renamed `{path}` to `{renamed}`: the exporting machine allows this file name, Windows doesn't."
        ));
        renames.insert(key, renamed);
    }
    Ok(renames)
}

/// Puts `_<number>` behind the file name of `path`, before its extension.
fn numbered(path: &str, number: u32) -> String {
    let name = path.rfind('/').map_or(0, |slash| slash + 1);
    let end = match path[name..].rfind('.') {
        Some(dot) if dot > 0 => name + dot,
        _ => path.len(),
    };
    format!("{}_{number}{}", &path[..end], &path[end..])
}

fn namespace_of(name: &str) -> &str {
    name.rfind('/').map_or(name, |slash| &name[..slash])
}

fn read_u64(bytes: &[u8], offset: usize) -> u64 {
    let mut buffer = [0u8; 8];
    buffer.copy_from_slice(&bytes[offset..offset + 8]);
    u64::from_le_bytes(buffer)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    const NAME: &str = "NexusMods.Loadouts.LoadoutItem/Name";
    const PARENT: &str = "NexusMods.Loadouts.LoadoutItem/Parent";
    const LOADOUT: &str = "NexusMods.Loadouts.LoadoutItem/Loadout";
    const LOADOUT_NAME: &str = "NexusMods.Loadouts.Loadout/Name";
    const INSTALLATION: &str = "NexusMods.Loadouts.Loadout/Installation";
    const HASH: &str = "NexusMods.Loadouts.LoadoutFile/Hash";
    const LIBRARY_ITEM: &str = "NexusMods.Loadouts.LibraryLinkedLoadoutItem/LibraryItem";
    const READ_ONLY: &str = "NexusMods.Loadouts.CollectionGroup/IsReadOnly";
    const NEXUS_COLLECTION: &str = "NexusMods.Collections.NexusCollectionLoadoutGroup/Collection";
    const SO_PARENT: &str = "NexusMods.SortOrder/ParentEntity";
    const SO_TYPE: &str = "NexusMods.SortOrder/SortOrderTypeId";
    const SOI_PARENT: &str = "NexusMods.SortOrderItem/ParentSortOrder";
    const SOI_KEY: &str = "NexusMods.RedModSortOrderItem/Mod";
    const UNKNOWN: &str = "Some.Future/Thing";
    const TARGET_PATH: &str = "NexusMods.Loadouts.LoadoutItemWithTargetPath/TargetPath";
    const LIBRARY_ITEM_NAME: &str = "NexusMods.Library.LibraryItem/Name";
    const NEXUS_FILE: &str = "NexusMods.NexusModsLibrary.NexusModsLibraryItem/FileMetadata";
    const NEXUS_MOD_PAGE: &str = "NexusMods.NexusModsLibrary.NexusModsFileMetadata/ModPage";
    const SHARED_COLLECTION: &str = "NexusMods.ManagedCollectionLoadoutGroup/Collection";

    fn attributes() -> Vec<(&'static str, u8)> {
        vec![
            (NAME, 13),
            (PARENT, 17),
            (LOADOUT, 17),
            (LOADOUT_NAME, 13),
            (INSTALLATION, 17),
            (HASH, 4),
            (LIBRARY_ITEM, 17),
            (READ_ONLY, 1),
            (NEXUS_COLLECTION, 17),
            (SO_PARENT, 5),
            (SO_TYPE, 5),
            (SOI_PARENT, 17),
            (SOI_KEY, 17),
            (UNKNOWN, 4),
            (TARGET_PATH, 64),
            (LIBRARY_ITEM_NAME, 13),
            (NEXUS_FILE, 17),
            (NEXUS_MOD_PAGE, 17),
            (SHARED_COLLECTION, 17),
        ]
    }

    fn index(name: &str) -> usize {
        attributes().iter().position(|(n, _)| *n == name).unwrap()
    }

    fn b64(bytes: &[u8]) -> String {
        BASE64.encode(bytes)
    }

    fn id(value: u64) -> String {
        b64(&value.to_le_bytes())
    }

    fn datom(name: &str, value: String) -> serde_json::Value {
        json!({ "a": index(name), "v": value })
    }

    fn request(entities: serde_json::Value, external: Vec<(u64, u64)>) -> PlanRequest {
        let manifest = json!({
            "formatVersion": 4,
            "loadoutEntity": 1,
            "attributes": attributes().iter().map(|(n, t)| json!({ "name": n, "tag": t })).collect::<Vec<_>>(),
            "entities": entities,
            "libraryItems": [
                { "id": 900, "entities": [ { "id": 901, "datoms": [ datom(NAME, b64(b"embedded")) ] } ] },
                { "id": 950 }
            ],
        });
        PlanRequest {
            manifest: manifest.to_string(),
            format_version: 4,
            // UNKNOWN is not known here; READ_ONLY has another type id only to show it is passed through.
            attributes: attributes()
                .iter()
                .enumerate()
                .filter(|(_, (n, _))| *n != UNKNOWN)
                .map(|(i, (n, t))| LocalAttribute {
                    name: n.to_string(),
                    id: 100 + i as u16,
                    tag: *t,
                })
                .collect(),
            embedded_library_items: vec![900],
            external: external
                .into_iter()
                .map(|(from, to)| ExternalId { from, to })
                .collect(),
            special: SpecialAttributes {
                sort_order_parent: SO_PARENT.into(),
                sort_order_type: SO_TYPE.into(),
                sort_order_item_parent: SOI_PARENT.into(),
                file_hash: HASH.into(),
                collection_read_only: READ_ONLY.into(),
                nexus_collection_namespace: "NexusMods.Collections.NexusCollectionLoadoutGroup"
                    .into(),
                set_on_import: vec![LOADOUT_NAME.into()],
                target_path: TARGET_PATH.into(),
                nexus_library_item_namespace: "NexusMods.NexusModsLibrary.NexusModsLibraryItem"
                    .into(),
                library_item_name: LIBRARY_ITEM_NAME.into(),
                shared_collection_namespace: "NexusMods.ManagedCollectionLoadoutGroup".into(),
                loadout_item_name: NAME.into(),
            },
            windows_file_names: false,
            known_locations: vec![57681],
        }
    }

    fn record(plan: &Plan, id: u64) -> &PlannedRecord {
        plan.records.iter().find(|r| r.id == id).unwrap()
    }

    fn sort_order_parent(owner: u64, kind: u64) -> String {
        let mut bytes = owner.to_le_bytes().to_vec();
        bytes.extend_from_slice(&kind.to_le_bytes());
        b64(&bytes)
    }

    fn sample() -> serde_json::Value {
        json!([
            { "id": 1, "datoms": [ datom(LOADOUT_NAME, b64(b"Mine")), datom(INSTALLATION, id(50)) ] },
            { "id": 2, "datoms": [ datom(NAME, b64(b"Mod")), datom(LOADOUT, id(1)), datom(LIBRARY_ITEM, id(950)), datom(UNKNOWN, id(7)) ] },
            { "id": 3, "datoms": [ datom(NAME, b64(b"file")), datom(PARENT, id(2)), datom(HASH, id(0xABCD)) ] },
            { "id": 4, "datoms": [ datom(NAME, b64(b"file2")), datom(PARENT, id(2)), datom(HASH, id(0xABCD)) ] },
            { "id": 5, "datoms": [ datom(NAME, b64(b"Collection")), datom(READ_ONLY, b64(&[1])), datom(NEXUS_COLLECTION, id(60)) ] },
            { "id": 10, "datoms": [ datom(SO_PARENT, sort_order_parent(1, 0)), datom(SO_TYPE, b64(&[9; 16])) ] },
            { "id": 11, "datoms": [ datom(SOI_PARENT, id(10)), datom(SOI_KEY, id(2)) ] },
            { "id": 12, "datoms": [ datom(SOI_PARENT, id(10)), datom(SOI_KEY, id(951)) ] },
        ])
    }

    #[test]
    fn translates_ids_and_leaves_slots_for_new_records() {
        let plan = plan(&request(sample(), vec![(50, 5000), (950, 9500)])).unwrap();

        let loadout = record(&plan, 1);
        assert_eq!(loadout.datoms.len(), 1, "the name is set on import");
        assert_eq!(loadout.datoms[0].v.0, 5000u64.to_le_bytes());
        assert!(loadout.datoms[0].refs.is_empty());

        let mod_ = record(&plan, 2);
        let loadout_ref = mod_
            .datoms
            .iter()
            .find(|d| d.a == 100 + index(LOADOUT) as u16)
            .unwrap();
        assert_eq!(loadout_ref.refs, vec![RefSlot { offset: 0, id: 1 }]);
        let library_ref = mod_
            .datoms
            .iter()
            .find(|d| d.a == 100 + index(LIBRARY_ITEM) as u16)
            .unwrap();
        assert_eq!(library_ref.v.0, 9500u64.to_le_bytes());
        assert_eq!(mod_.datoms.len(), 3, "the unknown attribute is skipped");

        assert!(plan.warnings.iter().any(|w| w.contains(UNKNOWN)));
        assert_eq!(
            record(&plan, 901).datoms.len(),
            1,
            "embedded library items are written too"
        );
        assert!(plan.records.iter().all(|r| r.id != 10 && r.id != 11));
        assert_eq!(plan.file_hashes, vec![0xABCD]);
    }

    #[test]
    fn makes_an_unlinked_nexus_collection_editable() {
        let plan = plan(&request(sample(), vec![(50, 5000)])).unwrap();

        let collection = record(&plan, 5);
        assert!(collection.make_editable);
        assert_eq!(collection.datoms.len(), 1, "only the name is kept");

        // Without the library item, the mod loses its library link but keeps the rest.
        let mod_ = record(&plan, 2);
        assert!(!mod_.make_editable);
        assert_eq!(mod_.datoms.len(), 2);
    }

    #[test]
    fn keeps_a_linked_nexus_collection_read_only() {
        let plan = plan(&request(sample(), vec![(50, 5000), (60, 6000)])).unwrap();

        let collection = record(&plan, 5);
        assert!(!collection.make_editable);
        assert_eq!(collection.datoms.len(), 3);
        assert!(collection
            .datoms
            .iter()
            .any(|d| d.v.0 == 6000u64.to_le_bytes()));
        assert!(collection.datoms.iter().any(|d| d.v.0 == [1]));
    }

    #[test]
    fn plans_load_orders_with_their_items() {
        let plan = plan(&request(sample(), vec![(50, 5000), (950, 9500)])).unwrap();

        assert_eq!(plan.load_orders.len(), 1);
        let order = &plan.load_orders[0];
        assert_eq!(order.id, 10);
        assert_eq!(order.owner, 1);
        assert_eq!(order.owner_kind, 0);
        assert_eq!(order.type_id.0, vec![9; 16]);
        assert_eq!(order.items.len(), 2);

        let first = order.items.iter().find(|i| i.id == 11).unwrap();
        assert_eq!(first.datoms.len(), 2);
        assert!(first
            .datoms
            .iter()
            .any(|d| d.refs == vec![RefSlot { offset: 0, id: 10 }]));
        assert!(first
            .datoms
            .iter()
            .any(|d| d.refs == vec![RefSlot { offset: 0, id: 2 }]));

        // An item pointing at something that doesn't exist loses that part only.
        let second = order.items.iter().find(|i| i.id == 12).unwrap();
        assert_eq!(second.datoms.len(), 1);
    }

    #[test]
    fn rejects_other_format_versions() {
        let mut r = request(sample(), vec![]);
        r.manifest = r
            .manifest
            .replace("\"formatVersion\":4", "\"formatVersion\":2");
        let error = plan(&r).unwrap_err().to_string();
        assert!(error.contains("early test version"), "{error}");

        assert!(check_version(r#"{"formatVersion":5}"#, 4)
            .unwrap_err()
            .to_string()
            .contains("newer version"));
        assert!(check_version("not json", 4).is_err());
        assert!(check_version(r#"{"formatVersion":4}"#, 4).is_ok());
        assert!(check_version(r#"{"formatVersion":3}"#, 4).is_ok());
        assert!(check_version(r#"{"formatVersion":2}"#, 4).is_err());
    }

    /// Two mods stored in the setup and a shared collection, with the Nexus Mods records they point to.
    fn with_related_records(related: serde_json::Value) -> PlanRequest {
        let mut entities = sample();
        entities.as_array_mut().unwrap().push(json!(
            { "id": 6, "datoms": [ datom(NAME, b64(b"Shared")), datom(SHARED_COLLECTION, id(70)) ] }
        ));
        let mut r = request(entities, vec![(50, 5000)]);
        let mut manifest: serde_json::Value = serde_json::from_str(&r.manifest).unwrap();
        manifest["libraryItems"] = json!([
            { "id": 900, "entities": [ { "id": 900, "datoms": [ datom(LIBRARY_ITEM_NAME, b64(b"Mod A")), datom(NEXUS_FILE, id(80)) ] } ] },
            { "id": 910, "entities": [ { "id": 910, "datoms": [ datom(LIBRARY_ITEM_NAME, b64(b"Mod B")), datom(NEXUS_FILE, id(81)) ] } ] },
        ]);
        manifest["relatedRecords"] = related;
        r.manifest = manifest.to_string();
        r.embedded_library_items = vec![900, 910];
        r
    }

    #[test]
    fn writes_related_records_unless_they_exist_here() {
        let mut r = with_related_records(json!([
            { "entity": { "id": 70, "datoms": [ datom(NAME, b64(b"page")) ] } },
            { "entity": { "id": 80, "datoms": [ datom(NAME, b64(b"file")), datom(NEXUS_MOD_PAGE, id(90)) ] } },
            { "entity": { "id": 81, "datoms": [ datom(NAME, b64(b"file")), datom(NEXUS_MOD_PAGE, id(90)) ] } },
            { "entity": { "id": 90, "datoms": [ datom(NAME, b64(b"mod page")) ] } },
            { "entity": { "id": 99, "datoms": [ datom(NAME, b64(b"nothing points here")) ] } },
        ]));
        r.external.push(ExternalId { from: 81, to: 8100 });
        let plan = plan(&r).unwrap();

        let link = |id: u64| {
            record(&plan, id)
                .datoms
                .iter()
                .find(|d| d.a == 100 + index(NEXUS_FILE) as u16)
                .unwrap()
        };
        assert_eq!(link(900).refs, vec![RefSlot { offset: 0, id: 80 }]);
        assert_eq!(link(910).v.0, 8100u64.to_le_bytes());
        assert_eq!(record(&plan, 6).datoms.len(), 2);

        let written = |id: u64| plan.records.iter().filter(|r| r.id == id).count();
        assert_eq!([70, 80, 81, 90, 99].map(written), [1, 1, 0, 1, 0]);
        assert!(plan.warnings.iter().all(|w| !w.contains("lost")));
    }

    #[test]
    fn warns_about_lost_nexus_links_in_older_setups() {
        let mut r = with_related_records(json!([]));
        r.manifest = r
            .manifest
            .replace("\"formatVersion\":4", "\"formatVersion\":3");
        let plan = plan(&r).unwrap();

        assert_eq!(record(&plan, 900).datoms.len(), 1);
        assert_eq!(record(&plan, 6).datoms.len(), 1);
        assert!(plan.warnings.iter().any(|w| w.contains("Mod A, Mod B")));
        assert!(plan.warnings.iter().any(|w| w.contains("`Shared` lost")));
    }

    #[test]
    fn reports_a_changed_attribute_type() {
        let mut r = request(sample(), vec![]);
        r.attributes
            .iter_mut()
            .find(|a| a.name == HASH)
            .unwrap()
            .tag = 3;
        let plan = plan(&r).unwrap();

        assert!(plan
            .warnings
            .iter()
            .any(|w| w.contains(HASH) && w.contains("type changed")));
        assert!(record(&plan, 3).datoms.iter().all(|d| d.tag != 4));
    }

    #[test]
    fn serializes_for_the_dotnet_side() {
        let json = serde_json::to_value(PlannedRecord {
            id: 1,
            datoms: vec![PlannedDatom {
                a: 2,
                tag: 17,
                v: Bytes(vec![1, 0, 0, 0, 0, 0, 0, 0]),
                refs: vec![RefSlot { offset: 0, id: 1 }],
            }],
            make_editable: false,
        })
        .unwrap();
        assert_eq!(
            json,
            json!({ "id": 1, "datoms": [ { "a": 2, "tag": 17, "v": "AQAAAAAAAAA=", "refs": [ { "offset": 0, "id": 1 } ] } ] })
        );
    }

    /// A real `TargetPath` value from a setup exported on Linux: record 0xC3, location 57681 (`Game`),
    /// `red4ext/plugins/ArchiveXL/ArchiveXL.log?`.
    const REAL_LINUX_TARGET_PATH: &str =
        "wwAAAAAAAAJR4XJlZDRleHQvcGx1Z2lucy9BcmNoaXZlWEwvQXJjaGl2ZVhMLmxvZz8=";

    fn target_path(record_id: u64, path: &str) -> String {
        let mut bytes = record_id.to_le_bytes().to_vec();
        bytes.extend_from_slice(&57681u16.to_le_bytes());
        bytes.extend_from_slice(path.as_bytes());
        b64(&bytes)
    }

    fn with_paths(paths: &[serde_json::Value]) -> serde_json::Value {
        let mut entities = sample();
        for (i, path) in paths.iter().enumerate() {
            entities.as_array_mut().unwrap().push(json!({
                "id": 20 + i as u64,
                "datoms": [ datom(NAME, b64(b"file")), datom(PARENT, id(2)), datom(TARGET_PATH, path.as_str().unwrap().to_string()) ],
            }));
        }
        entities
    }

    /// The record the real value points to, as an existing record here (id 7777).
    fn real_path_owner() -> (u64, u64) {
        let original = BASE64.decode(REAL_LINUX_TARGET_PATH).unwrap();
        (read_u64(&original, 0), 7777)
    }

    fn path_value(plan: &Plan, record_id: u64) -> &PlannedDatom {
        record(plan, record_id)
            .datoms
            .iter()
            .find(|d| d.a == 100 + index(TARGET_PATH) as u16)
            .unwrap()
    }

    #[test]
    fn renames_paths_windows_refuses_on_windows() {
        let mut r = request(
            with_paths(&[
                json!(REAL_LINUX_TARGET_PATH),
                json!(target_path(2, "r6/config/<a>b:c|d?e*f\"g\u{1}h/ok.txt")),
                json!(target_path(2, "archive/pc/mod/fine.archive")),
            ]),
            vec![(50, 5000), real_path_owner()],
        );
        r.windows_file_names = true;
        let plan = plan(&r).unwrap();

        let real = path_value(&plan, 20);
        let original = BASE64.decode(REAL_LINUX_TARGET_PATH).unwrap();
        assert_eq!(
            &real.v.0[..8],
            7777u64.to_le_bytes(),
            "the record id is translated"
        );
        assert_eq!(&real.v.0[8..10], &original[8..10], "the location is kept");
        assert_eq!(&real.v.0[10..], b"red4ext/plugins/ArchiveXL/ArchiveXL.log_");
        assert!(plan
            .warnings
            .iter()
            .any(|w| w.contains("`red4ext/plugins/ArchiveXL/ArchiveXL.log?`")
                && w.contains("`red4ext/plugins/ArchiveXL/ArchiveXL.log_`")));

        let every = path_value(&plan, 21);
        assert_eq!(&every.v.0[10..], b"r6/config/_a_b_c_d_e_f_g_h/ok.txt");
        assert_eq!(
            every.refs,
            vec![RefSlot { offset: 0, id: 2 }],
            "the record id inside stays a slot"
        );

        let fine = path_value(&plan, 22);
        assert_eq!(
            fine.v.0,
            BASE64
                .decode(target_path(2, "archive/pc/mod/fine.archive"))
                .unwrap()
        );
        assert_eq!(
            plan.warnings
                .iter()
                .filter(|w| w.starts_with("Renamed"))
                .count(),
            2
        );
    }

    fn renamed_paths(paths: &[&str]) -> Vec<String> {
        let entities: Vec<_> = paths.iter().map(|p| json!(target_path(2, p))).collect();
        let mut r = request(with_paths(&entities), vec![(50, 5000)]);
        r.windows_file_names = true;
        let plan = plan(&r).unwrap();
        (0..paths.len())
            .map(|i| {
                String::from_utf8(path_value(&plan, 20 + i as u64).v.0[10..].to_vec()).unwrap()
            })
            .collect()
    }

    #[test]
    fn different_files_never_get_the_same_windows_name() {
        // `a_.txt` already has the name `a?.txt` and `A*.txt` would get. The same path in another mod (an override,
        // in any case) must still be the same path afterwards.
        assert_eq!(
            renamed_paths(&[
                "mod/a?.txt",
                "mod/a_.txt",
                "mod/A*.txt",
                "MOD/A?.txt",
                "mod/log?",
                "mod/log_"
            ]),
            [
                "mod/a__3.txt",
                "mod/a_.txt",
                "mod/A__2.txt",
                "mod/a__3.txt",
                "mod/log__2",
                "mod/log_"
            ]
        );
    }

    #[test]
    fn renames_reserved_names_and_trailing_dots_and_spaces() {
        assert_eq!(
            renamed_paths(&[
                "mod./file.txt",
                "mod/file. ",
                "mod/AUX.lua",
                "con/x.txt",
                "mod/com1",
                "mod/console.lua",
                "mod/.hidden",
            ]),
            [
                "mod_/file.txt",
                "mod/file__",
                "mod/AUX_.lua",
                "con_/x.txt",
                "mod/com1_",
                "mod/console.lua",
                "mod/.hidden",
            ]
        );
    }

    #[test]
    fn keeps_paths_unchanged_elsewhere() {
        let plan = plan(&request(
            with_paths(&[json!(REAL_LINUX_TARGET_PATH)]),
            vec![(50, 5000), real_path_owner()],
        ))
        .unwrap();

        assert_eq!(
            path_value(&plan, 20).v.0[8..],
            BASE64.decode(REAL_LINUX_TARGET_PATH).unwrap()[8..]
        );
        assert!(plan.warnings.iter().all(|w| !w.starts_with("Renamed")));
    }

    #[test]
    fn refuses_paths_that_lead_out_of_the_game_folder() {
        for path in ["../a.txt", "mod/../../a.txt", "mod\\..\\a.txt", "/etc/a"] {
            for windows in [false, true] {
                let mut r = request(with_paths(&[json!(target_path(2, path))]), vec![(50, 5000)]);
                r.windows_file_names = windows;
                let error = plan(&r).unwrap_err().to_string();
                assert!(error.contains(path), "{error}");
            }
        }
    }

    #[test]
    fn leaves_out_files_in_locations_the_game_does_not_have() {
        let mut save = 7777u64.to_le_bytes().to_vec();
        save.extend_from_slice(&1234u16.to_le_bytes());
        save.extend_from_slice(b"campaign.sav");
        let entities = json!([
            { "id": 1, "datoms": [] },
            { "id": 20, "datoms": [
                datom(TARGET_PATH, REAL_LINUX_TARGET_PATH.into()),
                datom(HASH, id(11)),
            ] },
            { "id": 21, "datoms": [ datom(TARGET_PATH, b64(&save)), datom(HASH, id(12)) ] },
        ]);
        let plan = plan(&request(entities, vec![(50, 5000), real_path_owner()])).unwrap();

        assert!(plan.records.iter().any(|r| r.id == 20));
        assert!(plan.records.iter().all(|r| r.id != 21));
        assert_eq!(plan.file_hashes, vec![11]);
        assert_eq!(
            plan.warnings
                .iter()
                .filter(|w| w.starts_with("Left out 1 file"))
                .count(),
            1
        );
    }

    #[test]
    fn rejects_a_damaged_target_path_on_windows() {
        let mut r = request(with_paths(&[json!(b64(&[1, 2, 3]))]), vec![(50, 5000)]);
        r.windows_file_names = true;
        assert!(plan(&r).unwrap_err().to_string().contains("damaged"));
    }
}
