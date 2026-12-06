//! Checks a folder the user points the app at ("add a game from a folder").
//!
//! The .NET side knows the games (their main file and store ids) and keeps the record of added folders. This module
//! does the disk work: [`inspect`] says which of the given games a folder holds, where the game's top folder really
//! is when the user picked a folder inside or above it, whether the game is a Windows or a Linux build, and which
//! store installed it. The store matters because the app can only recognise a game version, check its files and
//! start it through the store when it knows the store's own ids:
//! - Steam: the folder is `<library>/steamapps/common/<installdir>` and `<library>/steamapps/appmanifest_<id>.acf`
//!   names that folder. The manifest gives the build and depot manifest ids; the Proton prefix is
//!   `<library>/steamapps/compatdata/<id>/pfx`.
//! - GOG: the folder holds `goggame-<id>.info` (JSON) with the build id; DLCs have their own files.

use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;
use crate::{steam, vdf};

/// How many folders above the picked one are tried as the game's top folder.
const MAX_LEVELS_UP: usize = 6;
/// Appmanifests are a few KiB; anything bigger is not one.
const MAX_MANIFEST_BYTES: u64 = 4 << 20;

/// What a game looks like on disk.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GameSignature {
    /// The caller's name for the game; returned unchanged.
    pub id: String,
    /// The game's main file, relative to its top folder, with `/` separators.
    pub primary_file: String,
    #[serde(default)]
    pub steam_app_ids: Vec<u32>,
    #[serde(default)]
    pub gog_product_ids: Vec<u64>,
}

/// A folder and the games it may hold.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectRequest {
    /// Full path of the folder.
    pub path: String,
    pub games: Vec<GameSignature>,
    /// Also try the folders above `path` and the folders directly inside it. Off when re-checking a stored folder.
    #[serde(default)]
    pub search_nearby: bool,
}

/// What [`inspect`] found.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Inspection {
    /// Whether `path` is a folder that can be read.
    pub exists: bool,
    /// One entry per game found, in the order the games were given. A game is only reported once, at the folder
    /// closest to `path`.
    pub matches: Vec<GameMatch>,
}

/// A game found in or near the inspected folder.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct GameMatch {
    pub id: String,
    /// The game's top folder.
    pub root: String,
    /// Whether `root` is the inspected folder itself.
    pub exact: bool,
    /// What the main file is built for.
    pub platform: Platform,
    pub steam: Option<SteamInstall>,
    pub gog: Option<GogInstall>,
}

/// The kind of executable a game's main file is.
#[derive(Debug, Serialize, PartialEq, Eq, Clone, Copy)]
#[serde(rename_all = "camelCase")]
pub enum Platform {
    Windows,
    Linux,
    /// Neither a Windows nor a Linux executable (a script, or unreadable).
    Unknown,
}

/// A game folder inside a Steam library.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct SteamInstall {
    pub app_id: u32,
    pub build_id: Option<String>,
    /// Manifest id of every installed depot, in depot id order.
    pub manifest_ids: Vec<String>,
    /// Steam id of the account that installed the game (0 if the manifest doesn't say). Its launch options apply.
    pub last_owner: u64,
    /// The library's `steamapps` folder.
    pub steamapps: String,
    /// The Proton prefix (`compatdata/<id>/pfx`), when it exists.
    pub wine_prefix: Option<String>,
}

/// A game folder installed by GOG (Galaxy or an offline installer).
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct GogInstall {
    pub product_id: u64,
    pub build_id: Option<String>,
    /// Product ids of installed DLCs, sorted.
    pub dlc_product_ids: Vec<u64>,
}

/// Looks for the given games in a folder.
pub fn inspect(request: &InspectRequest) -> Result<Inspection, ScanError> {
    let path = Path::new(&request.path);
    if !path.is_absolute() {
        return Err(ScanError::Invalid(format!(
            "not a full path: {}",
            request.path
        )));
    }

    if !path.is_dir() {
        return Ok(Inspection {
            exists: false,
            matches: Vec::new(),
        });
    }

    let candidates = candidates(path, request.search_nearby);
    let mut matches = Vec::new();
    for game in &request.games {
        let Some(relative) = safe_relative(&game.primary_file) else {
            return Err(ScanError::Invalid(format!(
                "main file of {} is not a relative path: {}",
                game.id, game.primary_file
            )));
        };

        for candidate in &candidates {
            let primary = candidate.join(&relative);
            if !primary.is_file() {
                continue;
            }

            matches.push(GameMatch {
                id: game.id.clone(),
                root: candidate.to_string_lossy().into_owned(),
                exact: candidate == path,
                platform: platform_of(&primary),
                steam: steam_install(candidate, &game.steam_app_ids),
                gog: gog_install(candidate, &game.gog_product_ids),
            });
            break;
        }
    }

    Ok(Inspection {
        exists: true,
        matches,
    })
}

/// The folders to try, closest first: the folder itself, the folders above it, then the folders directly inside it.
fn candidates(path: &Path, search_nearby: bool) -> Vec<PathBuf> {
    let mut result = vec![path.to_path_buf()];
    if !search_nearby {
        return result;
    }

    result.extend(
        path.ancestors()
            .skip(1)
            .take(MAX_LEVELS_UP)
            .map(Path::to_path_buf),
    );

    if let Ok(entries) = fs::read_dir(path) {
        let mut children: Vec<PathBuf> = entries
            .filter_map(Result::ok)
            .map(|entry| entry.path())
            .filter(|child| child.is_dir())
            .collect();
        children.sort();
        result.extend(children);
    }

    result
}

/// Turns a `/`-separated relative path into a path, refusing anything that could leave the folder.
fn safe_relative(value: &str) -> Option<PathBuf> {
    let mut result = PathBuf::new();
    let mut any = false;
    for part in value.split(['/', '\\']) {
        if part.is_empty() || part == "." {
            continue;
        }
        if part == ".." || part.contains(':') {
            return None;
        }
        result.push(part);
        any = true;
    }
    any.then_some(result)
}

fn platform_of(file: &Path) -> Platform {
    let mut magic = [0u8; 4];
    let read = fs::File::open(file).and_then(|mut f| f.read(&mut magic));
    match read {
        Ok(n) if n >= 4 && magic == [0x7F, b'E', b'L', b'F'] => Platform::Linux,
        Ok(n) if n >= 2 && magic[..2] == *b"MZ" => Platform::Windows,
        _ => Platform::Unknown,
    }
}

fn name_is(path: &Path, expected: &str) -> bool {
    path.file_name()
        .and_then(|name| name.to_str())
        .is_some_and(|name| name.eq_ignore_ascii_case(expected))
}

fn steam_install(root: &Path, app_ids: &[u32]) -> Option<SteamInstall> {
    let common = root.parent()?;
    let steamapps = common.parent()?;
    if !name_is(common, "common") || !name_is(steamapps, "steamapps") {
        return None;
    }
    let folder_name = root.file_name()?.to_str()?;

    for &app_id in app_ids {
        let manifest_path = steamapps.join(format!("appmanifest_{app_id}.acf"));
        let Some(text) = read_small_text(&manifest_path) else {
            continue;
        };
        let Some(document) = vdf::parse(&text) else {
            continue;
        };
        let Ok(manifest) = steam::parse_app_manifest(&document) else {
            continue;
        };

        // The manifest must be for this folder: a library can hold a stale manifest of a moved game.
        if manifest.app_id != app_id || !manifest.install_dir.eq_ignore_ascii_case(folder_name) {
            continue;
        }

        let build_id = document
            .section("AppState")
            .and_then(|state| state.text("buildid"))
            .filter(|value| !value.is_empty())
            .map(str::to_string);

        let mut depots = manifest.installed_depots;
        depots.sort_by_key(|depot| depot.depot_id);

        let prefix = steamapps
            .join("compatdata")
            .join(app_id.to_string())
            .join("pfx");

        return Some(SteamInstall {
            app_id,
            build_id,
            manifest_ids: depots
                .iter()
                .map(|depot| depot.manifest_id.to_string())
                .collect(),
            last_owner: manifest.last_owner,
            steamapps: steamapps.to_string_lossy().into_owned(),
            wine_prefix: prefix
                .is_dir()
                .then(|| prefix.to_string_lossy().into_owned()),
        });
    }

    None
}

fn gog_install(root: &Path, product_ids: &[u64]) -> Option<GogInstall> {
    if product_ids.is_empty() {
        return None;
    }

    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Info {
        game_id: Option<String>,
        root_game_id: Option<String>,
        build_id: Option<String>,
    }

    let mut infos: Vec<(u64, Option<u64>, Option<String>)> = Vec::new();
    for entry in fs::read_dir(root).ok()?.filter_map(Result::ok) {
        let name = entry.file_name();
        let Some(name) = name.to_str() else { continue };
        let lower = name.to_ascii_lowercase();
        if !lower.starts_with("goggame-") || !lower.ends_with(".info") {
            continue;
        }
        let Some(text) = read_small_text(&entry.path()) else {
            continue;
        };
        let Ok(info) = serde_json::from_str::<Info>(&text) else {
            continue;
        };
        let Some(game_id) = info.game_id.and_then(|id| id.parse::<u64>().ok()) else {
            continue;
        };
        let root_id = info.root_game_id.and_then(|id| id.parse::<u64>().ok());
        infos.push((game_id, root_id, info.build_id.filter(|b| !b.is_empty())));
    }

    let (product_id, _, build_id) = infos
        .iter()
        .find(|(id, _, _)| product_ids.contains(id))?
        .clone();

    let mut dlc_product_ids: Vec<u64> = infos
        .iter()
        .filter(|(id, root_id, _)| *id != product_id && *root_id == Some(product_id))
        .map(|(id, _, _)| *id)
        .collect();
    dlc_product_ids.sort_unstable();
    dlc_product_ids.dedup();

    Some(GogInstall {
        product_id,
        build_id,
        dlc_product_ids,
    })
}

fn read_small_text(path: &Path) -> Option<String> {
    let metadata = fs::metadata(path).ok()?;
    if !metadata.is_file() || metadata.len() > MAX_MANIFEST_BYTES {
        return None;
    }
    let bytes = fs::read(path).ok()?;
    let text = String::from_utf8_lossy(&bytes);
    Some(text.trim_start_matches('\u{feff}').to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use tempfile::TempDir;

    const CYBERPUNK: &str = "bin/x64/Cyberpunk2077.exe";

    fn cyberpunk() -> GameSignature {
        GameSignature {
            id: "cp".to_string(),
            primary_file: CYBERPUNK.to_string(),
            steam_app_ids: vec![1091500],
            gog_product_ids: vec![1423049311],
        }
    }

    fn write(path: &Path, contents: &[u8]) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, contents).unwrap();
    }

    fn request(path: &Path, search_nearby: bool) -> InspectRequest {
        InspectRequest {
            path: path.to_string_lossy().into_owned(),
            games: vec![cyberpunk()],
            search_nearby,
        }
    }

    const MANIFEST: &str = r#"
"AppState"
{
	"appid"		"1091500"
	"name"		"Cyberpunk 2077"
	"installdir"		"Cyberpunk 2077"
	"buildid"		"17134712"
	"LastOwner"		"76561190000000000"
	"InstalledDepots"
	{
		"1091501"
		{
			"manifest"		"5524772468349393427"
			"size"		"63512532480"
		}
		"1091503"
		{
			"manifest"		"1193044343483785853"
			"size"		"12"
			"dlcappid"		"2138330"
		}
	}
	"UserConfig"
	{
		"language"		"english"
	}
}
"#;

    #[test]
    fn missing_folder_does_not_exist() {
        let dir = TempDir::new().unwrap();
        let result = inspect(&request(&dir.path().join("nope"), true)).unwrap();
        assert!(!result.exists);
        assert!(result.matches.is_empty());
    }

    #[test]
    fn relative_path_is_refused() {
        let request = InspectRequest {
            path: "games/cp".to_string(),
            games: vec![cyberpunk()],
            search_nearby: false,
        };
        assert!(matches!(inspect(&request), Err(ScanError::Invalid(_))));
    }

    #[test]
    fn primary_file_may_not_leave_the_folder() {
        let dir = TempDir::new().unwrap();
        let mut request = request(dir.path(), false);
        request.games[0].primary_file = "../outside.exe".to_string();
        assert!(matches!(inspect(&request), Err(ScanError::Invalid(_))));
    }

    #[test]
    fn folder_without_the_game_has_no_match() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join("readme.txt"), b"hello");
        let result = inspect(&request(dir.path(), true)).unwrap();
        assert!(result.exists);
        assert!(result.matches.is_empty());
    }

    #[test]
    fn plain_folder_is_found_without_a_store() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join(CYBERPUNK), b"MZ\x90\x00rest");
        let result = inspect(&request(dir.path(), false)).unwrap();
        assert_eq!(result.matches.len(), 1);
        let found = &result.matches[0];
        assert_eq!(found.id, "cp");
        assert!(found.exact);
        assert_eq!(found.root, dir.path().to_string_lossy());
        assert_eq!(found.platform, Platform::Windows);
        assert_eq!(found.steam, None);
        assert_eq!(found.gog, None);
    }

    #[test]
    fn linux_and_unknown_executables_are_told_apart() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join(CYBERPUNK), b"\x7FELF\x02\x01");
        assert_eq!(
            inspect(&request(dir.path(), false)).unwrap().matches[0].platform,
            Platform::Linux
        );
        write(&dir.path().join(CYBERPUNK), b"#!/bin/sh\n");
        assert_eq!(
            inspect(&request(dir.path(), false)).unwrap().matches[0].platform,
            Platform::Unknown
        );
    }

    #[test]
    fn folder_inside_the_game_finds_the_top_folder() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join(CYBERPUNK), b"MZ");
        let inner = dir.path().join("bin").join("x64");

        let result = inspect(&request(&inner, true)).unwrap();
        assert_eq!(result.matches.len(), 1);
        assert!(!result.matches[0].exact);
        assert_eq!(result.matches[0].root, dir.path().to_string_lossy());

        // a stored folder is checked as it is
        assert!(inspect(&request(&inner, false)).unwrap().matches.is_empty());
    }

    #[test]
    fn folder_above_the_game_finds_it_one_level_down() {
        let dir = TempDir::new().unwrap();
        let game = dir.path().join("Cyberpunk 2077");
        write(&game.join(CYBERPUNK), b"MZ");
        fs::create_dir_all(dir.path().join("Another Game")).unwrap();

        let result = inspect(&request(dir.path(), true)).unwrap();
        assert_eq!(result.matches.len(), 1);
        assert_eq!(result.matches[0].root, game.to_string_lossy());
        assert!(!result.matches[0].exact);
    }

    #[test]
    fn steam_library_folder_reports_depots_and_prefix() {
        let dir = TempDir::new().unwrap();
        let steamapps = dir.path().join("SteamLibrary").join("steamapps");
        let game = steamapps.join("common").join("Cyberpunk 2077");
        write(&game.join(CYBERPUNK), b"MZ");
        write(
            &steamapps.join("appmanifest_1091500.acf"),
            MANIFEST.as_bytes(),
        );

        let result = inspect(&request(&game, false)).unwrap();
        let steam = result.matches[0].steam.as_ref().expect("steam install");
        assert_eq!(steam.app_id, 1091500);
        assert_eq!(steam.build_id.as_deref(), Some("17134712"));
        assert_eq!(steam.last_owner, 76561190000000000);
        assert_eq!(
            steam.manifest_ids,
            vec!["5524772468349393427", "1193044343483785853"]
        );
        assert_eq!(steam.steamapps, steamapps.to_string_lossy());
        assert_eq!(steam.wine_prefix, None);

        let prefix = steamapps.join("compatdata").join("1091500").join("pfx");
        fs::create_dir_all(&prefix).unwrap();
        let result = inspect(&request(&game, false)).unwrap();
        assert_eq!(
            result.matches[0].steam.as_ref().unwrap().wine_prefix,
            Some(prefix.to_string_lossy().into_owned())
        );
    }

    #[test]
    fn steam_manifest_for_another_folder_is_ignored() {
        let dir = TempDir::new().unwrap();
        let steamapps = dir.path().join("steamapps");
        let game = steamapps.join("common").join("Cyberpunk Copy");
        write(&game.join(CYBERPUNK), b"MZ");
        write(
            &steamapps.join("appmanifest_1091500.acf"),
            MANIFEST.as_bytes(),
        );

        let result = inspect(&request(&game, false)).unwrap();
        assert_eq!(result.matches.len(), 1);
        assert_eq!(result.matches[0].steam, None);
    }

    #[test]
    fn broken_steam_manifest_is_ignored() {
        let dir = TempDir::new().unwrap();
        let steamapps = dir.path().join("steamapps");
        let game = steamapps.join("common").join("Cyberpunk 2077");
        write(&game.join(CYBERPUNK), b"MZ");
        write(
            &steamapps.join("appmanifest_1091500.acf"),
            b"\"AppState\" { \"installdir\" ",
        );

        let result = inspect(&request(&game, false)).unwrap();
        assert_eq!(result.matches[0].steam, None);
    }

    #[test]
    fn gog_folder_reports_build_and_dlcs() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join(CYBERPUNK), b"MZ");
        write(
            &dir.path().join("goggame-1423049311.info"),
            br#"{"buildId":"57680000000000000","gameId":"1423049311","rootGameId":"1423049311","name":"Cyberpunk 2077"}"#,
        );
        write(
            &dir.path().join("goggame-1256837418.info"),
            br#"{"buildId":"57680000000000000","gameId":"1256837418","rootGameId":"1423049311","name":"Phantom Liberty"}"#,
        );
        write(&dir.path().join("goggame-1.info"), b"not json");

        let result = inspect(&request(dir.path(), false)).unwrap();
        assert_eq!(
            result.matches[0].gog,
            Some(GogInstall {
                product_id: 1423049311,
                build_id: Some("57680000000000000".to_string()),
                dlc_product_ids: vec![1256837418],
            })
        );
    }

    #[test]
    fn several_games_are_matched_in_order() {
        let dir = TempDir::new().unwrap();
        write(&dir.path().join("Other.exe"), b"MZ");
        write(&dir.path().join(CYBERPUNK), b"MZ");
        let request = InspectRequest {
            path: dir.path().to_string_lossy().into_owned(),
            games: vec![
                GameSignature {
                    id: "missing".to_string(),
                    primary_file: "Missing.exe".to_string(),
                    steam_app_ids: vec![],
                    gog_product_ids: vec![],
                },
                cyberpunk(),
                GameSignature {
                    id: "other".to_string(),
                    primary_file: "Other.exe".to_string(),
                    steam_app_ids: vec![],
                    gog_product_ids: vec![],
                },
            ],
            search_nearby: true,
        };

        let ids: Vec<String> = inspect(&request)
            .unwrap()
            .matches
            .into_iter()
            .map(|m| m.id)
            .collect();
        assert_eq!(ids, vec!["cp", "other"]);
    }
}
