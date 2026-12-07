//! The list of files GOG ships in one build of a game, with their sizes and MD5s.
//!
//! GOG's content system lists every build of a product (`content-system.gog.com/.../builds?generation=2`). A build's
//! manifest names its depots (one per product and language set), and each depot manifest
//! (`cdn.gog.com/content-system/v2/meta/..`) lists its files. Manifests are zlib-compressed JSON. The installed build
//! id comes from the game folder (`goggame-<id>.info`), which the locators already read.
//!
//! The lists are public for most games, so a sign-in is only used when one is saved, and needed only when GOG refuses
//! to answer without one.

use std::collections::{BTreeMap, BTreeSet};
use std::sync::atomic::AtomicBool;

use serde::{Deserialize, Deserializer, Serialize};

use crate::fingerprint::ScanError;
use crate::gog_account::{self, TokenError};
use crate::http;

/// Which build of which game, and the installed DLCs.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ListRequest {
    /// The GOG account folder; a saved sign-in there is used when GOG wants one.
    pub folder: String,
    pub product_id: u64,
    pub build_id: u64,
    /// Product ids of installed DLCs, whose depots belong to the game folder too.
    #[serde(default)]
    pub dlc_product_ids: Vec<u64>,
}

/// One file of the build.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct GogFile {
    /// Path relative to the game folder, with `/` separators.
    pub path: String,
    /// The contents the file may have. Depots of different languages can ship different content for the same path;
    /// any of them counts as original.
    pub variants: Vec<GogFileVariant>,
}

/// One possible content of a file.
#[derive(Debug, Serialize, PartialEq, Eq, PartialOrd, Ord, Clone)]
#[serde(rename_all = "camelCase")]
pub struct GogFileVariant {
    pub size: u64,
    /// MD5, lowercase hex.
    pub md5: String,
}

/// The answer.
#[derive(Debug, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct FileList {
    /// GOG wants a sign-in to list this build (nobody is signed in, or the saved sign-in was refused).
    pub needs_sign_in: bool,
    /// The saved sign-in was refused and forgotten.
    pub sign_in_rejected: bool,
    /// `windows` or `linux`: which kind of build it is.
    pub os: Option<String>,
    pub version_name: Option<String>,
    pub files: Vec<GogFile>,
}

/// GOG writes ids as strings or numbers depending on the endpoint.
fn id<'de, D: Deserializer<'de>>(deserializer: D) -> Result<u64, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Id {
        Number(u64),
        Text(String),
    }
    match Id::deserialize(deserializer)? {
        Id::Number(n) => Ok(n),
        Id::Text(s) => s.trim().parse().map_err(serde::de::Error::custom),
    }
}

#[derive(Deserialize)]
struct BuildList {
    #[serde(default)]
    items: Vec<BuildEntry>,
}

#[derive(Deserialize)]
struct BuildEntry {
    #[serde(deserialize_with = "id")]
    build_id: u64,
    #[serde(default)]
    version_name: Option<String>,
    #[serde(default)]
    generation: Option<u32>,
    #[serde(default)]
    link: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BuildManifest {
    #[serde(default)]
    depots: Vec<BuildDepot>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BuildDepot {
    manifest: String,
    #[serde(deserialize_with = "id")]
    product_id: u64,
}

#[derive(Deserialize)]
struct DepotManifest {
    depot: Depot,
}

#[derive(Deserialize)]
struct Depot {
    #[serde(default)]
    items: Vec<DepotItem>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DepotItem {
    #[serde(rename = "type")]
    kind: String,
    #[serde(default)]
    path: String,
    #[serde(default)]
    md5: Option<String>,
    #[serde(default)]
    chunks: Vec<Chunk>,
    #[serde(default)]
    sfc_ref: Option<SfcRef>,
}

#[derive(Deserialize)]
struct Chunk {
    #[serde(default)]
    md5: Option<String>,
    #[serde(default)]
    size: u64,
}

#[derive(Deserialize)]
struct SfcRef {
    #[serde(default)]
    size: u64,
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

fn parse<T: for<'de> Deserialize<'de>>(body: Vec<u8>, what: &str) -> Result<T, ScanError> {
    let json = http::maybe_inflate(body)?;
    serde_json::from_slice(&json).map_err(|e| invalid(format!("unexpected {what} from GOG: {e}")))
}

fn is_md5(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|b| b.is_ascii_hexdigit())
}

/// Adds the files of one depot manifest to `files` (path -> possible contents).
fn add_depot(depot: DepotManifest, files: &mut BTreeMap<String, BTreeSet<GogFileVariant>>) {
    for item in depot.depot.items {
        if item.kind != "DepotFile" || item.path.is_empty() {
            continue;
        }
        // Whole-file MD5; a file of one chunk is that chunk
        let md5 = match (item.md5, item.chunks.as_slice()) {
            (Some(md5), _) => md5,
            (None, [only]) => match &only.md5 {
                Some(md5) => md5.clone(),
                None => continue,
            },
            _ => continue,
        };
        let md5 = md5.to_ascii_lowercase();
        if !is_md5(&md5) {
            continue;
        }
        let size = if item.chunks.is_empty() {
            item.sfc_ref.map(|r| r.size).unwrap_or(0)
        } else {
            item.chunks.iter().map(|c| c.size).sum()
        };
        let path = item
            .path
            .replace('\\', "/")
            .trim_start_matches('/')
            .to_string();
        files
            .entry(path)
            .or_default()
            .insert(GogFileVariant { size, md5 });
    }
}

fn depot_url(manifest: &str) -> Result<String, ScanError> {
    if manifest.len() < 5 || !manifest.bytes().all(|b| b.is_ascii_alphanumeric()) {
        return Err(invalid(format!("odd depot manifest id `{manifest}`")));
    }
    Ok(format!(
        "https://cdn.gog.com/content-system/v2/meta/{}/{}/{manifest}",
        &manifest[..2],
        &manifest[2..4]
    ))
}

/// Asks GOG for `url`, first without a sign-in and then with the saved one if GOG refuses.
enum Fetched {
    Body(Vec<u8>),
    NotFound,
    NeedsSignIn { rejected: bool },
}

fn fetch(
    url: &str,
    folder: &str,
    token: &mut Option<String>,
    cancel: &AtomicBool,
) -> Result<Fetched, ScanError> {
    let response = http::get(url, token.as_deref(), cancel)?;
    if response.ok() {
        return Ok(Fetched::Body(response.body));
    }
    if response.status == 404 {
        return Ok(Fetched::NotFound);
    }
    if matches!(response.status, 401 | 403) && token.is_none() {
        match gog_account::access_token(folder, cancel)? {
            Ok(access) => {
                *token = Some(access);
                return fetch(url, folder, token, cancel);
            }
            Err(TokenError::SignedOut) => return Ok(Fetched::NeedsSignIn { rejected: false }),
            Err(TokenError::Rejected) => return Ok(Fetched::NeedsSignIn { rejected: true }),
        }
    }
    if matches!(response.status, 401 | 403) {
        return Ok(Fetched::NeedsSignIn { rejected: false });
    }
    Err(invalid(format!(
        "GOG answered HTTP {} for {url}",
        response.status
    )))
}

/// Lists the files of one build. See the module docs.
pub fn list(request: &ListRequest, cancel: &AtomicBool) -> Result<FileList, ScanError> {
    let mut token: Option<String> = None;
    // A build id belongs to one OS; Windows first, as most games (and Proton installs) are Windows builds
    let mut found = None;
    for os in ["windows", "linux"] {
        let url = format!(
            "https://content-system.gog.com/products/{}/os/{os}/builds?generation=2",
            request.product_id
        );
        let builds: BuildList = match fetch(&url, &request.folder, &mut token, cancel)? {
            Fetched::Body(body) => parse(body, "build list")?,
            Fetched::NotFound => continue,
            Fetched::NeedsSignIn { rejected } => {
                return Ok(FileList {
                    needs_sign_in: true,
                    sign_in_rejected: rejected,
                    ..FileList::default()
                })
            }
        };
        if let Some(build) = builds
            .items
            .into_iter()
            .find(|b| b.build_id == request.build_id)
        {
            found = Some((os, build));
            break;
        }
    }

    let Some((os, build)) = found else {
        return Err(invalid(format!(
            "GOG doesn't list build {} of product {}; it may be on a private branch",
            request.build_id, request.product_id
        )));
    };
    if build.generation.unwrap_or(2) != 2 {
        return Err(invalid(format!(
            "build {} uses GOG's old manifest format, which isn't supported",
            request.build_id
        )));
    }
    let Some(link) = build.link else {
        return Err(invalid(format!(
            "GOG lists no manifest for build {}",
            request.build_id
        )));
    };

    let manifest: BuildManifest = match fetch(&link, &request.folder, &mut token, cancel)? {
        Fetched::Body(body) => parse(body, "build manifest")?,
        Fetched::NotFound => {
            return Err(invalid(format!(
                "GOG has no manifest for build {}",
                request.build_id
            )))
        }
        Fetched::NeedsSignIn { rejected } => {
            return Ok(FileList {
                needs_sign_in: true,
                sign_in_rejected: rejected,
                ..FileList::default()
            })
        }
    };

    let products: BTreeSet<u64> = std::iter::once(request.product_id)
        .chain(request.dlc_product_ids.iter().copied())
        .collect();
    let mut files = BTreeMap::new();
    for depot in manifest
        .depots
        .iter()
        .filter(|d| products.contains(&d.product_id))
    {
        let url = depot_url(&depot.manifest)?;
        match fetch(&url, &request.folder, &mut token, cancel)? {
            Fetched::Body(body) => add_depot(parse(body, "depot manifest")?, &mut files),
            Fetched::NotFound => {
                return Err(invalid(format!(
                    "GOG has no depot manifest {}",
                    depot.manifest
                )))
            }
            Fetched::NeedsSignIn { rejected } => {
                return Ok(FileList {
                    needs_sign_in: true,
                    sign_in_rejected: rejected,
                    ..FileList::default()
                })
            }
        }
    }

    Ok(FileList {
        needs_sign_in: false,
        sign_in_rejected: false,
        os: Some(os.to_string()),
        version_name: build.version_name,
        files: files
            .into_iter()
            .map(|(path, variants)| GogFile {
                path,
                variants: variants.into_iter().collect(),
            })
            .collect(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn reads_build_lists_with_string_ids() {
        let body = br#"{"total_count":2,"count":2,"items":[
            {"build_id":"57262960488216227","product_id":"1423049311","os":"windows","branch":null,"version_name":"2.3","tags":[],"public":true,"date_published":"2025-07-17T08:00:00+0000","generation":2,"link":"https://cdn.gog.com/content-system/v2/meta/92/ab/92ab"},
            {"build_id":57262960488216228,"product_id":"1423049311","os":"windows","generation":1,"link":null}
        ]}"#;
        let list: BuildList = parse(body.to_vec(), "build list").unwrap();
        assert_eq!(list.items.len(), 2);
        assert_eq!(list.items[0].build_id, 57262960488216227);
        assert_eq!(list.items[0].version_name.as_deref(), Some("2.3"));
        assert_eq!(list.items[1].build_id, 57262960488216228);
        assert_eq!(list.items[1].generation, Some(1));
    }

    #[test]
    fn reads_zlib_build_manifests() {
        let json = br#"{"baseProductId":"1423049311","buildId":"1","depots":[
            {"compressedSize":1,"languages":["*"],"manifest":"aabbccdd11","productId":"1423049311","size":1},
            {"compressedSize":1,"languages":["en-US"],"manifest":"eeff001122","productId":"2138709302","size":1}
        ],"installDirectory":"Cyberpunk 2077"}"#;
        let mut encoder =
            flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
        encoder.write_all(json).unwrap();
        let manifest: BuildManifest = parse(encoder.finish().unwrap(), "build manifest").unwrap();
        assert_eq!(manifest.depots.len(), 2);
        assert_eq!(manifest.depots[1].product_id, 2138709302);
        assert_eq!(
            depot_url(&manifest.depots[0].manifest).unwrap(),
            "https://cdn.gog.com/content-system/v2/meta/aa/bb/aabbccdd11"
        );
    }

    #[test]
    fn rejects_odd_depot_ids() {
        assert!(depot_url("../../x").is_err());
        assert!(depot_url("ab").is_err());
    }

    #[test]
    fn collects_files_from_depots() {
        let english: DepotManifest = serde_json::from_str(
            r#"{"depot":{"items":[
                {"type":"DepotFile","path":"bin\\x64\\Cyberpunk2077.exe","md5":"0123456789ABCDEF0123456789abcdef","chunks":[{"md5":"11111111111111111111111111111111","size":10,"compressedMd5":"x","compressedSize":5},{"md5":"22222222222222222222222222222222","size":15,"compressedMd5":"y","compressedSize":5}]},
                {"type":"DepotFile","path":"archive\\pc\\content\\lang_en.archive","chunks":[{"md5":"33333333333333333333333333333333","size":7,"compressedMd5":"z","compressedSize":3}]},
                {"type":"DepotFile","path":"small.txt","chunks":[{"md5":"44444444444444444444444444444444","size":3,"compressedMd5":"z","compressedSize":3}],"sfcRef":{"offset":0,"size":3}},
                {"type":"DepotFile","path":"no-hash.bin","chunks":[{"md5":"55555555555555555555555555555555","size":1},{"md5":"66666666666666666666666666666666","size":1}]},
                {"type":"DepotDirectory","path":"bin"},
                {"type":"DepotLink","path":"link","target":"bin"}
            ],"smallFilesContainer":{"chunks":[]}}}"#,
        )
        .unwrap();
        let french: DepotManifest = serde_json::from_str(
            r#"{"depot":{"items":[
                {"type":"DepotFile","path":"archive\\pc\\content\\lang_en.archive","chunks":[{"md5":"77777777777777777777777777777777","size":7}]}
            ]}}"#,
        )
        .unwrap();

        let mut files = BTreeMap::new();
        add_depot(english, &mut files);
        add_depot(french, &mut files);

        let exe: Vec<_> = files["bin/x64/Cyberpunk2077.exe"].iter().cloned().collect();
        assert_eq!(
            exe,
            vec![GogFileVariant {
                size: 25,
                md5: "0123456789abcdef0123456789abcdef".into()
            }]
        );

        let archive = &files["archive/pc/content/lang_en.archive"];
        assert_eq!(
            archive.len(),
            2,
            "either language's content counts as original"
        );

        assert_eq!(files["small.txt"].iter().next().unwrap().size, 3);
        assert!(
            !files.contains_key("no-hash.bin"),
            "no whole-file MD5 to compare with"
        );
        assert!(!files.contains_key("bin"));
        assert!(!files.contains_key("link"));
    }
}
