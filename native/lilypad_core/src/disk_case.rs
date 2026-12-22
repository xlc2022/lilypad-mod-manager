//! Spells file paths the way the disk does.
//!
//! The app matches paths ignoring case, as Windows and Wine do, but a Linux disk tells `Plugins` and `plugins` apart.
//! Two mods that spell a folder differently must still end up in one folder: Wine looks into only one of them, so the
//! game would miss the files in the other. The same goes for replacing or deleting a file whose name on disk is spelled
//! differently from the loadout.

use std::collections::hash_map::Entry;
use std::collections::{HashMap, HashSet};
use std::io::ErrorKind;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::fingerprint::ScanError;
use crate::sync_plan::path_key;

/// Paths to spell.
#[derive(Debug, Deserialize)]
pub struct SpellRequest {
    /// Folders the paths are relative to. Their own spelling is not changed.
    pub roots: Vec<String>,
    pub paths: Vec<PathToSpell>,
}

#[derive(Debug, Deserialize)]
pub struct PathToSpell {
    /// Index into [`SpellRequest::roots`].
    pub root: usize,
    /// Relative to the root, with `/` separators.
    pub path: String,
}

#[derive(Debug, Serialize)]
pub struct SpellResult {
    /// One relative path per requested path, in the same order.
    pub paths: Vec<String>,
}

/// The names in one folder: what is on disk, plus what earlier paths of the request will create there.
#[derive(Default)]
struct Names {
    /// Spellings by the key they match by. There can be several on a case-sensitive disk.
    by_key: HashMap<String, Vec<String>>,
}

impl Names {
    fn read(folder: &Path, gone: &HashSet<PathBuf>) -> Result<Names, ScanError> {
        let mut names = Names::default();
        let entries = match std::fs::read_dir(folder) {
            Ok(entries) => entries,
            Err(e) if matches!(e.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory) => {
                return Ok(names)
            }
            Err(e) => return Err(unreadable(folder, &e)),
        };
        for entry in entries {
            let entry = entry.map_err(|e| unreadable(folder, &e))?;
            if !gone.is_empty() && gone.contains(&entry.path()) {
                continue;
            }
            // The app can't hold names that aren't Unicode, so none of its paths can mean this one
            if let Ok(name) = entry.file_name().into_string() {
                names.add(name);
            }
        }
        // The order of a folder's entries is up to the file system
        for spellings in names.by_key.values_mut() {
            spellings.sort_unstable();
        }
        Ok(names)
    }

    fn add(&mut self, name: String) {
        self.by_key
            .entry(path_key(&name).into_owned())
            .or_default()
            .push(name);
    }

    /// The exact name if it exists, else the same name in another case, else the name itself, which later paths reuse.
    fn spell(&mut self, name: &str) -> String {
        if let Some(spellings) = self.by_key.get(path_key(name).as_ref()) {
            if !spellings.iter().any(|s| s == name) {
                return spellings[0].clone();
            }
        } else {
            self.add(name.to_string());
        }
        name.to_string()
    }
}

/// Whether a part of a path is only a name. `..` leads out of the folder, and so do a drive (`C:`) and a backslash on
/// Windows.
pub fn is_plain(name: &str) -> bool {
    !matches!(name, "." | "..")
        && !name.contains('\0')
        && !(cfg!(windows) && name.contains(['\\', ':']))
}

fn unreadable(folder: &Path, error: &std::io::Error) -> ScanError {
    ScanError::Invalid(format!("couldn't read {}: {error}", folder.display()))
}

/// Spells every path with the folder and file names that exist on disk. Names that don't exist yet are spelled like the
/// first path of the request that has them.
///
/// A path that could leave its root is an error. Paths come from mods, collections and setup files that anyone can make.
pub fn spell(request: &SpellRequest) -> Result<SpellResult, ScanError> {
    spell_without(request, &HashSet::new())
}

/// Like [`spell`], as if the files in `gone` (full paths) had been deleted.
pub fn spell_without(
    request: &SpellRequest,
    gone: &HashSet<PathBuf>,
) -> Result<SpellResult, ScanError> {
    let mut folders: HashMap<PathBuf, Names> = HashMap::new();
    let mut paths = Vec::with_capacity(request.paths.len());
    for item in &request.paths {
        let root = request
            .roots
            .get(item.root)
            .ok_or_else(|| ScanError::Invalid(format!("there is no root {}", item.root)))?;
        let mut folder = PathBuf::from(root);
        let mut spelled = String::with_capacity(item.path.len());
        for name in item.path.split('/').filter(|name| !name.is_empty()) {
            if !is_plain(name) {
                return Err(ScanError::Invalid(format!(
                    "\"{}\" isn't a path inside the game folder",
                    item.path
                )));
            }
            let names = match folders.entry(folder.clone()) {
                Entry::Occupied(entry) => entry.into_mut(),
                Entry::Vacant(entry) => entry.insert(Names::read(&folder, gone)?),
            };
            let name = names.spell(name);
            folder.push(&name);
            if !spelled.is_empty() {
                spelled.push('/');
            }
            spelled.push_str(&name);
        }
        paths.push(spelled);
    }
    Ok(SpellResult { paths })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spell_all(root: &Path, paths: &[&str]) -> Vec<String> {
        let request = SpellRequest {
            roots: vec![root.to_string_lossy().into_owned()],
            paths: paths
                .iter()
                .map(|path| PathToSpell {
                    root: 0,
                    path: path.to_string(),
                })
                .collect(),
        };
        spell(&request).unwrap().paths
    }

    #[test]
    fn uses_the_names_on_disk() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(dir.path().join("bin/x64/Plugins")).unwrap();
        std::fs::write(dir.path().join("bin/x64/Plugins/Mod.dll"), b"").unwrap();
        assert_eq!(
            spell_all(
                dir.path(),
                &[
                    "BIN/x64/plugins/mod.DLL",
                    "bin/X64/plugins/New/File.txt",
                    ""
                ]
            ),
            [
                "bin/x64/Plugins/Mod.dll",
                "bin/x64/Plugins/New/File.txt",
                ""
            ]
        );
    }

    #[test]
    fn new_folders_get_one_spelling() {
        let dir = tempfile::tempdir().unwrap();
        assert_eq!(
            spell_all(
                dir.path(),
                &[
                    "r6/Scripts/a.reds",
                    "R6/scripts/b.reds",
                    "r6/SCRIPTS/A.reds"
                ]
            ),
            [
                "r6/Scripts/a.reds",
                "r6/Scripts/b.reds",
                "r6/Scripts/a.reds"
            ]
        );
    }

    #[test]
    fn a_path_that_leaves_the_root_is_an_error() {
        let dir = tempfile::tempdir().unwrap();
        for path in ["../out", "a/../../out", "a/./b", ".."] {
            let request = SpellRequest {
                roots: vec![dir.path().to_string_lossy().into_owned()],
                paths: vec![PathToSpell {
                    root: 0,
                    path: path.to_string(),
                }],
            };
            let error = spell(&request).unwrap_err().to_string();
            assert!(error.contains(path), "{error}");
        }
        assert_eq!(spell_all(dir.path(), &["a..b/...c"]), ["a..b/...c"]);
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn an_exact_name_wins_over_another_case() {
        let dir = tempfile::tempdir().unwrap();
        for name in ["Mods", "mods"] {
            std::fs::create_dir(dir.path().join(name)).unwrap();
        }
        assert_eq!(
            spell_all(dir.path(), &["mods/a", "Mods/b", "MODS/c"]),
            ["mods/a", "Mods/b", "Mods/c"]
        );
    }
}
