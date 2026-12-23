//! Steam library detection: finds the Steam installation, its library folders (`libraryfolders.vdf`) and the
//! games installed in them (`appmanifest_<appid>.acf`), with each game's depots and Proton prefix.
//!
//! Replaces GameFinder's Steam handler for the app's `SteamLocator`. The .NET side supplies the candidate Steam
//! folders (it reads the Windows registry); everything on disk is read here.

use std::collections::HashSet;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;
use crate::vdf::{self, Vdf};

/// What to look for.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FindRequest {
    /// Candidate Steam installation folders, in order of preference. The first one that is a valid Steam
    /// installation (it has `config/libraryfolders.vdf` or `steamapps/libraryfolders.vdf`) is used.
    pub roots: Vec<String>,
    /// Only report these app ids. Empty means every game.
    #[serde(default)]
    pub app_ids: Vec<u32>,
}

/// What was found.
#[derive(Debug, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct FindResult {
    /// The Steam installation that was used, or `None` if no candidate was valid.
    pub steam_path: Option<String>,
    /// Every library folder, the Steam folder included.
    pub libraries: Vec<String>,
    pub games: Vec<SteamGame>,
    /// Problems that skipped a library or a manifest. They never fail the whole call.
    pub errors: Vec<String>,
}

#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct SteamGame {
    pub app_id: u32,
    pub name: String,
    /// The game folder: `<library>/steamapps/common/<installdir>`.
    pub path: String,
    pub library: String,
    pub manifest_path: String,
    pub state_flags: u32,
    /// SteamID64 of the account that last owned the game, or 0.
    pub last_owner: u64,
    pub installed_depots: Vec<InstalledDepot>,
    /// The Wine prefix Proton made for the game (`<library>/steamapps/compatdata/<appid>/pfx`), if it exists.
    pub proton_prefix: Option<String>,
}

#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct InstalledDepot {
    pub depot_id: u32,
    pub manifest_id: u64,
    pub size: u64,
    /// The DLC the depot belongs to (`dlcappid`), or `None` for a depot of the game itself. Steam hands out a DLC
    /// depot's manifests and keys under the DLC's app id.
    pub dlc_app_id: Option<u32>,
}

/// Request for what Steam installed in one game folder.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledAppRequest {
    /// The game folder: `<library>/steamapps/common/<installdir>`.
    pub game_folder: String,
    pub app_id: u32,
}

/// What Steam installed in a game folder, from its `appmanifest_<appid>.acf`.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct InstalledApp {
    pub app_id: u32,
    /// Every installed depot with the manifest Steam put on disk.
    pub installed_depots: Vec<InstalledDepot>,
    /// The branch the files come from (`MountedConfig.BetaKey`); `public` when Steam names none.
    pub branch: String,
}

/// Request for a game's launch options from `userdata/<account>/config/localconfig.vdf`.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LaunchOptionsRequest {
    pub steam_path: String,
    /// SteamID64 of the account (the game's `lastOwner`).
    pub owner: u64,
    pub app_id: u32,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LaunchOptionsResult {
    /// The launch options, or `None` if the account has none for this game or has no config file.
    pub launch_options: Option<String>,
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

fn read_vdf(path: &Path) -> Result<Vdf, String> {
    let bytes =
        std::fs::read(path).map_err(|e| format!("couldn't read {}: {e}", path.display()))?;
    let text = String::from_utf8_lossy(&bytes);
    vdf::parse(&text).ok_or_else(|| {
        format!(
            "couldn't read {}: it isn't a valid Steam file",
            path.display()
        )
    })
}

// ---------------------------------------------------------------------------------------------------------------
// Steam
// ---------------------------------------------------------------------------------------------------------------

/// Steam keeps the library list in `config/libraryfolders.vdf` (read by GameFinder) and in
/// `steamapps/libraryfolders.vdf`. Either one makes a folder a Steam installation; both are read.
fn library_folders_files(steam: &Path) -> [PathBuf; 2] {
    [
        steam.join("config").join("libraryfolders.vdf"),
        steam.join("steamapps").join("libraryfolders.vdf"),
    ]
}

fn is_steam_installation(path: &Path) -> bool {
    library_folders_files(path).iter().any(|f| f.is_file())
}

fn display(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

/// Folder identity for de-duplication: the canonical path when it can be resolved (`~/.steam/steam` is usually a
/// link to `~/.local/share/Steam`), otherwise the path itself.
fn identity(path: &Path) -> PathBuf {
    std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf())
}

/// Library folders listed in `libraryfolders.vdf`. Handles the current format (`"0" { "path" "..." }`) and the
/// old one (`"1" "D:\\SteamLibrary"`).
pub fn parse_library_folders(document: &Vdf) -> Vec<String> {
    let Some(root) = document.section("libraryfolders") else {
        return Vec::new();
    };
    let mut result = Vec::new();
    for (key, value) in root.entries() {
        if !key.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        match value {
            Vdf::Text(path) => result.push(path.to_string()),
            Vdf::Section(_) => {
                if let Some(path) = value.text("path") {
                    result.push(path.to_string());
                }
            }
        }
    }
    result
}

/// Reads one `appmanifest_<appid>.acf`.
pub fn parse_app_manifest(document: &Vdf) -> Result<ParsedManifest, String> {
    let state = document
        .get("AppState")
        .ok_or("it has no `AppState` section")?;
    let app_id = state
        .text("appid")
        .ok_or("it has no `appid`")?
        .trim()
        .parse::<u32>()
        .map_err(|e| format!("bad `appid`: {e}"))?;
    let install_dir = state
        .text("installdir")
        .filter(|d| !d.is_empty())
        .ok_or("it has no `installdir`")?
        .to_string();
    let number = |key: &str| state.text(key).and_then(|v| v.trim().parse::<u64>().ok());

    let mut depots = Vec::new();
    if let Some(installed) = state.get("InstalledDepots") {
        for (key, value) in installed.entries() {
            let (Ok(depot_id), Some(manifest_id)) = (
                key.trim().parse::<u32>(),
                value
                    .text("manifest")
                    .and_then(|m| m.trim().parse::<u64>().ok()),
            ) else {
                continue;
            };
            depots.push(InstalledDepot {
                depot_id,
                manifest_id,
                size: value
                    .text("size")
                    .and_then(|s| s.trim().parse().ok())
                    .unwrap_or(0),
                dlc_app_id: value.text("dlcappid").and_then(|id| id.trim().parse().ok()),
            });
        }
    }

    // Steam writes the branch of the installed files as `MountedConfig.BetaKey`, and leaves it out for `public`.
    let branch = state
        .section("MountedConfig")
        .and_then(|config| config.text("BetaKey"))
        .map(str::trim)
        .filter(|key| !key.is_empty())
        .unwrap_or("public")
        .to_string();

    Ok(ParsedManifest {
        app_id,
        branch,
        name: state.text("name").unwrap_or_default().to_string(),
        install_dir,
        state_flags: number("StateFlags").unwrap_or(0) as u32,
        last_owner: number("LastOwner").unwrap_or(0),
        installed_depots: depots,
    })
}

#[derive(Debug, PartialEq, Eq)]
pub struct ParsedManifest {
    pub app_id: u32,
    pub branch: String,
    pub name: String,
    pub install_dir: String,
    pub state_flags: u32,
    pub last_owner: u64,
    pub installed_depots: Vec<InstalledDepot>,
}

/// Finds Steam, its libraries and its games.
pub fn find(request: &FindRequest) -> Result<FindResult, ScanError> {
    let mut result = FindResult::default();
    let Some(steam) = request
        .roots
        .iter()
        .map(PathBuf::from)
        .find(|root| is_steam_installation(root))
    else {
        return Ok(result);
    };
    result.steam_path = Some(display(&steam));

    // The Steam folder is always a library, even when the file doesn't say so.
    let mut libraries = vec![steam.clone()];
    for file in library_folders_files(&steam).iter().filter(|f| f.is_file()) {
        match read_vdf(file) {
            Ok(document) => libraries.extend(
                parse_library_folders(&document)
                    .into_iter()
                    .map(PathBuf::from),
            ),
            Err(e) => result.errors.push(e),
        }
    }

    let wanted: HashSet<u32> = request.app_ids.iter().copied().collect();
    let mut seen_libraries = HashSet::new();
    for library in libraries {
        if !seen_libraries.insert(identity(&library)) {
            continue;
        }
        let steamapps = library.join("steamapps");
        let entries = match std::fs::read_dir(&steamapps) {
            Ok(entries) => entries,
            Err(e) => {
                result.errors.push(format!(
                    "Steam library {} can't be read: {e}",
                    library.display()
                ));
                continue;
            }
        };
        result.libraries.push(display(&library));

        let mut manifests: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| {
                p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with("appmanifest_") && n.ends_with(".acf"))
            })
            .collect();
        manifests.sort();

        for manifest_path in manifests {
            let parsed = match read_vdf(&manifest_path).and_then(|d| {
                parse_app_manifest(&d)
                    .map_err(|e| format!("couldn't read {}: {e}", manifest_path.display()))
            }) {
                Ok(parsed) => parsed,
                Err(e) => {
                    result.errors.push(e);
                    continue;
                }
            };
            if !wanted.is_empty() && !wanted.contains(&parsed.app_id) {
                continue;
            }
            // A game listed in two libraries (left over from a move): the one that has the game folder counts,
            // otherwise the first.
            let game_folder = steamapps.join("common").join(&parsed.install_dir);
            let listed_before = result.games.iter().position(|g| g.app_id == parsed.app_id);
            if let Some(index) = listed_before {
                if Path::new(&result.games[index].path).is_dir() || !game_folder.is_dir() {
                    continue;
                }
                result.games.remove(index);
            }
            let prefix_folder = steamapps.join("compatdata").join(parsed.app_id.to_string());
            result.games.push(SteamGame {
                app_id: parsed.app_id,
                name: parsed.name,
                path: display(&game_folder),
                library: display(&library),
                manifest_path: display(&manifest_path),
                state_flags: parsed.state_flags,
                last_owner: parsed.last_owner,
                installed_depots: parsed.installed_depots,
                proton_prefix: prefix_folder
                    .is_dir()
                    .then(|| display(&prefix_folder.join("pfx"))),
            });
        }
    }
    Ok(result)
}

/// Steam's account id is the low 32 bits of the SteamID64.
fn account_id(owner: u64) -> u32 {
    (owner & 0xFFFF_FFFF) as u32
}

/// Reads a game's launch options for one account.
pub fn launch_options(request: &LaunchOptionsRequest) -> Result<LaunchOptionsResult, ScanError> {
    let path = Path::new(&request.steam_path)
        .join("userdata")
        .join(account_id(request.owner).to_string())
        .join("config")
        .join("localconfig.vdf");
    let document = read_vdf(&path).map_err(invalid)?;
    let options = document
        .get("UserLocalConfigStore")
        .and_then(|v| v.get("Software"))
        .and_then(|v| v.get("Valve"))
        .and_then(|v| v.get("Steam"))
        .and_then(|v| v.get("apps"))
        .and_then(|v| v.get(&request.app_id.to_string()))
        .and_then(|v| v.text("LaunchOptions"))
        .map(str::to_string);
    Ok(LaunchOptionsResult {
        launch_options: options,
    })
}

/// Reads what Steam installed in a game folder. Fails when the folder isn't in a Steam library or the library has no
/// app manifest of `app_id` for this folder: the caller asked about a game Steam doesn't (or no longer) manage there.
pub fn installed_app(request: &InstalledAppRequest) -> Result<InstalledApp, ScanError> {
    let folder = Path::new(&request.game_folder);
    let folder_name = folder
        .file_name()
        .and_then(|name| name.to_str())
        .ok_or_else(|| invalid(format!("not a game folder: {}", folder.display())))?;
    let named = |path: &Path, expected: &str| {
        path.file_name()
            .and_then(|name| name.to_str())
            .is_some_and(|name| name.eq_ignore_ascii_case(expected))
    };
    let steamapps = folder
        .parent()
        .filter(|common| named(common, "common"))
        .and_then(Path::parent)
        .filter(|steamapps| named(steamapps, "steamapps"))
        .ok_or_else(|| {
            invalid(format!(
                "{} isn't in a Steam library (`steamapps/common`)",
                folder.display()
            ))
        })?;

    let manifest_path = steamapps.join(format!("appmanifest_{}.acf", request.app_id));
    let document = read_vdf(&manifest_path).map_err(invalid)?;
    let manifest = parse_app_manifest(&document)
        .map_err(|e| invalid(format!("couldn't read {}: {e}", manifest_path.display())))?;
    if manifest.app_id != request.app_id || !manifest.install_dir.eq_ignore_ascii_case(folder_name)
    {
        return Err(invalid(format!(
            "{} is for another folder ({}) or app ({})",
            manifest_path.display(),
            manifest.install_dir,
            manifest.app_id
        )));
    }

    Ok(InstalledApp {
        app_id: manifest.app_id,
        installed_depots: manifest.installed_depots,
        branch: manifest.branch,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn reads_both_library_folder_formats() {
        let new = vdf::parse(
            r#""libraryfolders" { "0" { "path" "/a" "apps" { "10" "1" } } "1" { "path" "/b" } }"#,
        )
        .unwrap();
        assert_eq!(parse_library_folders(&new), vec!["/a", "/b"]);
        let old = vdf::parse(
            r#""LibraryFolders" { "TimeNextStatsReport" "1" "ContentStatsID" "2" "1" "D:\\SteamLibrary" }"#,
        )
        .unwrap();
        assert_eq!(parse_library_folders(&old), vec!["D:\\SteamLibrary"]);
    }

    const CYBERPUNK: &str = r#""AppState"
{
	"appid"		"1091500"
	"universe"		"1"
	"name"		"Cyberpunk 2077"
	"StateFlags"		"4"
	"installdir"		"Cyberpunk 2077"
	"LastOwner"		"76561197960287930"
	"InstalledDepots"
	{
		"1091501"
		{
			"manifest"		"7442526744440893932"
			"size"		"70000000000"
		}
		"1091502"
		{
			"manifest"		"18446744073709551615"
			"size"		"5"
			"dlcappid"		"2138330"
		}
	}
}
"#;

    #[test]
    fn reads_an_app_manifest() {
        let parsed = parse_app_manifest(&vdf::parse(CYBERPUNK).unwrap()).unwrap();
        assert_eq!(parsed.app_id, 1091500);
        assert_eq!(parsed.name, "Cyberpunk 2077");
        assert_eq!(parsed.install_dir, "Cyberpunk 2077");
        assert_eq!(parsed.state_flags, 4);
        assert_eq!(parsed.last_owner, 76561197960287930);
        assert_eq!(
            parsed.installed_depots,
            vec![
                InstalledDepot {
                    depot_id: 1091501,
                    manifest_id: 7442526744440893932,
                    size: 70000000000,
                    dlc_app_id: None
                },
                InstalledDepot {
                    depot_id: 1091502,
                    manifest_id: u64::MAX,
                    size: 5,
                    dlc_app_id: Some(2138330)
                },
            ]
        );
        assert!(parse_app_manifest(&vdf::parse(r#""AppState" { "name" "x" }"#).unwrap()).is_err());
    }

    fn write(path: &Path, text: &str) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, text).unwrap();
    }

    #[test]
    fn a_leftover_manifest_does_not_hide_the_installed_game() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        let library = dir.path().join("Library");
        write(
            &steam.join("config").join("libraryfolders.vdf"),
            &format!(
                r#""libraryfolders" {{ "0" {{ "path" "{}" }} "1" {{ "path" "{}" }} }}"#,
                display(&steam).replace('\\', "\\\\"),
                display(&library).replace('\\', "\\\\")
            ),
        );
        for root in [&steam, &library] {
            write(
                &root.join("steamapps").join("appmanifest_1091500.acf"),
                CYBERPUNK,
            );
        }
        let found = || {
            let games = find(&FindRequest {
                roots: vec![display(&steam)],
                app_ids: vec![],
            })
            .unwrap()
            .games;
            assert_eq!(games.len(), 1);
            games[0].path.clone()
        };
        let folder = |root: &Path| root.join("steamapps").join("common").join("Cyberpunk 2077");

        // Neither has the game folder: the first library
        assert_eq!(found(), display(&folder(&steam)));

        fs::create_dir_all(folder(&library)).unwrap();
        assert_eq!(found(), display(&folder(&library)));

        fs::create_dir_all(folder(&steam)).unwrap();
        assert_eq!(found(), display(&folder(&steam)));
    }

    #[test]
    fn reads_the_installed_depots_and_branch_of_a_game_folder() {
        let dir = tempfile::tempdir().unwrap();
        let steamapps = dir.path().join("Library").join("steamapps");
        let folder = steamapps.join("common").join("Cyberpunk 2077");
        fs::create_dir_all(&folder).unwrap();
        let request = |folder: &Path, app_id| InstalledAppRequest {
            game_folder: display(folder),
            app_id,
        };

        // No app manifest: Steam doesn't manage this folder
        assert!(installed_app(&request(&folder, 1091500)).is_err());

        write(&steamapps.join("appmanifest_1091500.acf"), CYBERPUNK);
        let app = installed_app(&request(&folder, 1091500)).unwrap();
        assert_eq!(app.app_id, 1091500);
        assert_eq!(app.branch, "public");
        assert_eq!(
            app.installed_depots
                .iter()
                .map(|d| (d.depot_id, d.manifest_id))
                .collect::<Vec<_>>(),
            vec![(1091501, 7442526744440893932), (1091502, u64::MAX)]
        );

        // The manifest names another folder
        let other = steamapps.join("common").join("Other");
        fs::create_dir_all(&other).unwrap();
        assert!(installed_app(&request(&other, 1091500)).is_err());
        // Not in a Steam library
        assert!(installed_app(&request(dir.path(), 1091500)).is_err());

        write(
            &steamapps.join("appmanifest_1091500.acf"),
            &CYBERPUNK.replace(
                "\"InstalledDepots\"",
                "\"MountedConfig\" { \"BetaKey\" \"beta\" }\n\t\"InstalledDepots\"",
            ),
        );
        assert_eq!(
            installed_app(&request(&folder, 1091500)).unwrap().branch,
            "beta"
        );
    }

    #[test]
    fn finds_games_in_every_library_with_proton_prefixes() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        let other = dir.path().join("Games");
        write(
            &steam.join("config/libraryfolders.vdf"),
            &format!(
                "\"libraryfolders\" {{ \"0\" {{ \"path\" \"{}\" }} \"1\" {{ \"path\" \"{}\" }} \"2\" {{ \"path\" \"{}\" }} }}",
                steam.display(),
                other.display(),
                dir.path().join("missing").display()
            )
            .replace('\\', "\\\\"),
        );
        write(
            &steam.join("steamapps/appmanifest_10.acf"),
            r#""AppState" { "appid" "10" "name" "Ten" "installdir" "Ten" }"#,
        );
        write(&steam.join("steamapps/appmanifest_11.acf"), "broken {");
        write(&other.join("steamapps/appmanifest_1091500.acf"), CYBERPUNK);
        // The same game left behind in another library: the first library wins.
        write(
            &other.join("steamapps/appmanifest_10.acf"),
            r#""AppState" { "appid" "10" "name" "Old" "installdir" "Ten" }"#,
        );
        fs::create_dir_all(other.join("steamapps/compatdata/1091500/pfx")).unwrap();

        let result = find(&FindRequest {
            roots: vec![display(&dir.path().join("nothing")), display(&steam)],
            app_ids: vec![],
        })
        .unwrap();

        assert_eq!(result.steam_path, Some(display(&steam)));
        assert_eq!(result.libraries, vec![display(&steam), display(&other)]);
        assert_eq!(result.errors.len(), 2, "{:?}", result.errors);
        let ids: Vec<u32> = result.games.iter().map(|g| g.app_id).collect();
        assert_eq!(ids, vec![10, 1091500]);
        assert_eq!(result.games[0].name, "Ten");
        assert_eq!(result.games[0].proton_prefix, None);
        let cyberpunk = &result.games[1];
        assert_eq!(
            cyberpunk.path,
            display(
                &other
                    .join("steamapps")
                    .join("common")
                    .join("Cyberpunk 2077")
            )
        );
        assert_eq!(
            cyberpunk.proton_prefix,
            Some(display(
                &other
                    .join("steamapps")
                    .join("compatdata")
                    .join("1091500")
                    .join("pfx")
            ))
        );

        let only = find(&FindRequest {
            roots: vec![display(&steam)],
            app_ids: vec![1091500],
        })
        .unwrap();
        assert_eq!(only.games.len(), 1);
    }

    #[test]
    fn no_steam_is_not_an_error() {
        let dir = tempfile::tempdir().unwrap();
        let result = find(&FindRequest {
            roots: vec![display(dir.path())],
            app_ids: vec![],
        })
        .unwrap();
        assert_eq!(result.steam_path, None);
        assert!(result.games.is_empty());
    }

    #[test]
    fn reads_launch_options() {
        let dir = tempfile::tempdir().unwrap();
        let owner = 76561197960287930u64;
        write(
            &dir.path().join(format!(
                "userdata/{}/config/localconfig.vdf",
                account_id(owner)
            )),
            r#""UserLocalConfigStore" { "Software" { "Valve" { "Steam" { "apps" { "1091500" { "LaunchOptions" "WINEDLLOVERRIDES=\"winmm,version=n,b\" %command%" } } } } } }"#,
        );
        let request = |app_id| LaunchOptionsRequest {
            steam_path: display(dir.path()),
            owner,
            app_id,
        };
        assert_eq!(
            launch_options(&request(1091500))
                .unwrap()
                .launch_options
                .as_deref(),
            Some("WINEDLLOVERRIDES=\"winmm,version=n,b\" %command%")
        );
        assert_eq!(launch_options(&request(1)).unwrap().launch_options, None);
        // Not knowing the options isn't the same as having none.
        let unknown_account = LaunchOptionsRequest {
            owner: owner + 1,
            ..request(1091500)
        };
        assert!(launch_options(&unknown_account).is_err());
        assert_eq!(account_id(owner), 22202);
    }
}
