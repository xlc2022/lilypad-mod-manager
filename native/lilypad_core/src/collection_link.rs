//! Re-linking imported Nexus Mods collections.
//!
//! A `.lpd` setup file holds the loadout's records exactly as they were on the exporting machine. A collection that
//! was downloaded from Nexus Mods points at records that are not part of the loadout: the collection, the revision,
//! the downloaded collection archive and one record per mod the revision lists ("downloads"). Their record ids only
//! mean something on the exporting machine. For each such collection the export also stores those ids, together
//! with the slug, the revision number and each download's position in the revision.
//!
//! On import, the .NET side makes sure the same revision is known on this machine (it downloads the collection
//! archive from Nexus Mods if needed) and passes this machine's ids here. [`plan`] matches the two by slug, revision
//! and download position and returns the id translations to use when the records are written. A collection is
//! re-linked completely or not at all: if anything is missing, it is reported and the .NET side imports it as an
//! editable local collection, which is what every import did before.

use std::collections::{BTreeMap, HashMap};

use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;

/// One mod of a collection revision: its record id and its position in the revision's mod list.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
pub struct DownloadRef {
    pub entity: u64,
    pub index: i32,
}

/// A Nexus Mods collection as the setup file recorded it (ids of the exporting machine).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportedCollection {
    /// The collection's record in the loadout.
    pub group: u64,
    /// Display name, for messages.
    pub name: String,
    pub slug: String,
    pub revision: u64,
    /// Record of the collection.
    pub collection_entity: u64,
    /// Record of the revision.
    pub revision_entity: u64,
    /// Record of the downloaded collection archive.
    pub library_file_entity: u64,
    /// Every mod the revision lists.
    pub downloads: Vec<DownloadRef>,
}

/// A collection revision known on this machine (ids of this machine).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalRevision {
    pub slug: String,
    pub revision: u64,
    pub collection_entity: u64,
    pub revision_entity: u64,
    /// Record of the downloaded collection archive, if it is in the library.
    #[serde(default)]
    pub library_file_entity: Option<u64>,
    pub downloads: Vec<DownloadRef>,
}

/// What to match.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlanRequest {
    pub exported: Vec<ExportedCollection>,
    pub local: Vec<LocalRevision>,
}

/// One id translation: the record `from` (exporting machine) is `to` on this machine.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub struct IdMapping {
    pub from: u64,
    pub to: u64,
}

/// Why a collection could not be re-linked.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum NotLinkedReason {
    /// The revision is not known on this machine (it could not be downloaded).
    RevisionUnavailable,
    /// The revision is known but its collection archive is not in the library.
    ArchiveMissing,
    /// The revision on this machine lists different mods than the exported one.
    #[serde(rename_all = "camelCase")]
    DownloadsDiffer { missing: usize },
    /// Another collection in the same setup already translated one of its records differently.
    Conflict,
}

/// A collection that will be imported as an editable local collection.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct NotLinked {
    pub group: u64,
    pub name: String,
    pub reason: NotLinkedReason,
}

/// The result of [`plan`].
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlanResult {
    /// Id translations for every re-linked collection, sorted by `from`.
    pub ids: Vec<IdMapping>,
    /// Groups of the re-linked collections, in request order.
    pub linked: Vec<u64>,
    /// Collections that stay unlinked, in request order.
    pub not_linked: Vec<NotLinked>,
}

/// Matches exported collections with the revisions known on this machine. See the module documentation.
pub fn plan(request: &PlanRequest) -> Result<PlanResult, ScanError> {
    let mut local: HashMap<(&str, u64), &LocalRevision> = HashMap::new();
    for revision in &request.local {
        local
            .entry((revision.slug.as_str(), revision.revision))
            .or_insert(revision);
    }

    let mut ids: BTreeMap<u64, u64> = BTreeMap::new();
    let mut result = PlanResult::default();

    for exported in &request.exported {
        let outcome = match local.get(&(exported.slug.as_str(), exported.revision)) {
            None => Err(NotLinkedReason::RevisionUnavailable),
            Some(here) => match_collection(exported, here),
        };

        let outcome = outcome.and_then(|mappings| {
            let conflict = mappings
                .iter()
                .any(|(from, to)| ids.get(from).is_some_and(|existing| existing != to));
            if conflict {
                Err(NotLinkedReason::Conflict)
            } else {
                Ok(mappings)
            }
        });

        match outcome {
            Ok(mappings) => {
                ids.extend(mappings);
                result.linked.push(exported.group);
            }
            Err(reason) => result.not_linked.push(NotLinked {
                group: exported.group,
                name: exported.name.clone(),
                reason,
            }),
        }
    }

    result.ids = ids
        .into_iter()
        .map(|(from, to)| IdMapping { from, to })
        .collect();
    Ok(result)
}

fn match_collection(
    exported: &ExportedCollection,
    here: &LocalRevision,
) -> Result<Vec<(u64, u64)>, NotLinkedReason> {
    let library_file = here
        .library_file_entity
        .ok_or(NotLinkedReason::ArchiveMissing)?;

    // A position that appears twice on this machine is ambiguous; treat it as missing.
    let mut by_index: HashMap<i32, Option<u64>> = HashMap::new();
    for download in &here.downloads {
        by_index
            .entry(download.index)
            .and_modify(|entity| *entity = None)
            .or_insert(Some(download.entity));
    }

    let mut mappings = Vec::with_capacity(exported.downloads.len() + 3);
    mappings.push((exported.collection_entity, here.collection_entity));
    mappings.push((exported.revision_entity, here.revision_entity));
    mappings.push((exported.library_file_entity, library_file));

    let mut missing = 0;
    for download in &exported.downloads {
        match by_index.get(&download.index) {
            Some(Some(entity)) => mappings.push((download.entity, *entity)),
            _ => missing += 1,
        }
    }

    if missing > 0 {
        return Err(NotLinkedReason::DownloadsDiffer { missing });
    }

    // The same exported record listed twice must translate the same way both times.
    let mut seen: HashMap<u64, u64> = HashMap::new();
    for (from, to) in &mappings {
        if let Some(existing) = seen.insert(*from, *to) {
            if existing != *to {
                return Err(NotLinkedReason::Conflict);
            }
        }
    }

    Ok(mappings)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn exported(
        group: u64,
        slug: &str,
        revision: u64,
        base: u64,
        count: i32,
    ) -> ExportedCollection {
        ExportedCollection {
            group,
            name: format!("{slug} r{revision}"),
            slug: slug.to_string(),
            revision,
            collection_entity: base,
            revision_entity: base + 1,
            library_file_entity: base + 2,
            downloads: (0..count)
                .map(|i| DownloadRef {
                    entity: base + 10 + i as u64,
                    index: i,
                })
                .collect(),
        }
    }

    fn local(slug: &str, revision: u64, base: u64, count: i32) -> LocalRevision {
        LocalRevision {
            slug: slug.to_string(),
            revision,
            collection_entity: base,
            revision_entity: base + 1,
            library_file_entity: Some(base + 2),
            // Listed in reverse, so the match has to go by position and not by order.
            downloads: (0..count)
                .rev()
                .map(|i| DownloadRef {
                    entity: base + 100 + i as u64,
                    index: i,
                })
                .collect(),
        }
    }

    #[test]
    fn links_a_collection_by_slug_revision_and_download_position() {
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 3)],
            local: vec![local("abc", 2, 5000, 3), local("abc", 3, 7000, 3)],
        };

        let result = plan(&request).unwrap();

        assert_eq!(result.linked, vec![1]);
        assert!(result.not_linked.is_empty());
        let ids: Vec<(u64, u64)> = result.ids.iter().map(|m| (m.from, m.to)).collect();
        assert_eq!(
            ids,
            vec![
                (1000, 7000),
                (1001, 7001),
                (1002, 7002),
                (1010, 7100),
                (1011, 7101),
                (1012, 7102),
            ]
        );
    }

    #[test]
    fn reports_a_revision_that_is_not_here() {
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 2)],
            local: vec![local("abc", 4, 7000, 2), local("xyz", 3, 8000, 2)],
        };

        let result = plan(&request).unwrap();

        assert!(result.linked.is_empty());
        assert!(result.ids.is_empty());
        assert_eq!(
            result.not_linked,
            vec![NotLinked {
                group: 1,
                name: "abc r3".into(),
                reason: NotLinkedReason::RevisionUnavailable
            }]
        );
    }

    #[test]
    fn reports_a_missing_collection_archive() {
        let mut here = local("abc", 3, 7000, 2);
        here.library_file_entity = None;
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 2)],
            local: vec![here],
        };

        let result = plan(&request).unwrap();

        assert_eq!(result.not_linked[0].reason, NotLinkedReason::ArchiveMissing);
        assert!(result.ids.is_empty());
    }

    #[test]
    fn links_nothing_of_a_collection_whose_mod_list_differs() {
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 4)],
            local: vec![local("abc", 3, 7000, 2)],
        };

        let result = plan(&request).unwrap();

        assert!(result.ids.is_empty());
        assert_eq!(
            result.not_linked[0].reason,
            NotLinkedReason::DownloadsDiffer { missing: 2 }
        );
    }

    #[test]
    fn treats_a_duplicated_position_as_missing() {
        let mut here = local("abc", 3, 7000, 2);
        here.downloads.push(DownloadRef {
            entity: 9999,
            index: 0,
        });
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 2)],
            local: vec![here],
        };

        let result = plan(&request).unwrap();

        assert_eq!(
            result.not_linked[0].reason,
            NotLinkedReason::DownloadsDiffer { missing: 1 }
        );
    }

    #[test]
    fn links_two_collections_independently() {
        let request = PlanRequest {
            exported: vec![
                exported(1, "abc", 3, 1000, 2),
                exported(2, "xyz", 1, 2000, 1),
            ],
            local: vec![local("abc", 3, 7000, 2)],
        };

        let result = plan(&request).unwrap();

        assert_eq!(result.linked, vec![1]);
        assert_eq!(result.not_linked.len(), 1);
        assert_eq!(result.not_linked[0].group, 2);
        assert_eq!(result.ids.len(), 5);
    }

    #[test]
    fn two_groups_of_the_same_revision_share_the_translation() {
        let request = PlanRequest {
            exported: vec![
                exported(1, "abc", 3, 1000, 2),
                exported(2, "abc", 3, 1000, 2),
            ],
            local: vec![local("abc", 3, 7000, 2)],
        };

        let result = plan(&request).unwrap();

        assert_eq!(result.linked, vec![1, 2]);
        assert_eq!(result.ids.len(), 5);
    }

    #[test]
    fn refuses_a_collection_that_would_translate_a_record_differently() {
        // Both exported collections claim record 1000, but they are different revisions here.
        let mut second = exported(2, "abc", 4, 3000, 1);
        second.collection_entity = 1000;
        let request = PlanRequest {
            exported: vec![exported(1, "abc", 3, 1000, 1), second],
            local: vec![local("abc", 3, 7000, 1), local("abc", 4, 8000, 1)],
        };

        let result = plan(&request).unwrap();

        assert_eq!(result.linked, vec![1]);
        assert_eq!(result.not_linked[0].reason, NotLinkedReason::Conflict);
        assert!(result.ids.iter().all(|m| m.to < 8000));
    }

    #[test]
    fn serializes_reasons_for_the_dotnet_side() {
        let json = serde_json::to_string(&PlanResult {
            ids: vec![IdMapping { from: 1, to: 2 }],
            linked: vec![],
            not_linked: vec![NotLinked {
                group: 3,
                name: "n".into(),
                reason: NotLinkedReason::DownloadsDiffer { missing: 4 },
            }],
        })
        .unwrap();

        assert_eq!(
            json,
            r#"{"ids":[{"from":1,"to":2}],"linked":[],"notLinked":[{"group":3,"name":"n","reason":{"kind":"downloadsDiffer","missing":4}}]}"#
        );
    }
}
