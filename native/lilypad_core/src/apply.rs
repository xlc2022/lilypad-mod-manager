//! Changes the game folder for the loadout synchronizer: backs up files, deletes and extracts them, and tidies up
//! folders. What happens to which file was decided by [`crate::sync_plan`]; the .NET side saves the results in the
//! database.
//!
//! Every path of a request is spelled the way the disk spells it ([`crate::disk_case`]) before it is touched.

use std::collections::{BTreeSet, HashSet};
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;

use rayon::prelude::*;
use serde::{Deserialize, Serialize};

use crate::disk_case::{self, PathToSpell, SpellRequest};
use crate::file_store::{FileStore, StoreError};
use crate::fingerprint::{to_dotnet_ticks, Progress, ScanError};
use crate::folder_change::FolderChange;
use crate::sync_plan::path_key;

/// How often progress is reported, in milliseconds.
const REPORT_INTERVAL: u64 = 100;

/// Files the Linux build makes executable, by lower-case extension. Archives don't say which files were.
#[cfg(unix)]
const EXECUTABLE: [&str; 10] = [
    "", ".sh", ".bin", ".run", ".py", ".pl", ".php", ".rb", ".out", ".elf",
];

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

fn failed(what: &str, path: &Path, error: std::io::Error) -> ScanError {
    invalid(format!("couldn't {what} {}: {error}", path.display()))
}

/// Full paths of `paths` (root index and path in it) on disk, as if the files in `gone` weren't there.
fn on_disk<'a>(
    roots: &[String],
    paths: impl Iterator<Item = (usize, &'a str)>,
    gone: &HashSet<PathBuf>,
) -> Result<Vec<PathBuf>, ScanError> {
    let request = SpellRequest {
        roots: roots.to_vec(),
        paths: paths
            .map(|(root, path)| PathToSpell {
                root,
                path: path.to_string(),
            })
            .collect(),
    };
    let spelled = disk_case::spell_without(&request, gone)?;
    Ok(request
        .paths
        .iter()
        .zip(spelled.paths)
        .map(|(asked, path)| Path::new(&roots[asked.root]).join(path))
        .collect())
}

/// A file or folder: the index of its root, and its path in it with `/` separators.
#[derive(Debug, Deserialize)]
pub struct Place(pub usize, pub String);

/// Files to back up.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackUpRequest {
    pub roots: Vec<String>,
    pub files: Vec<FileToBackUp>,
    /// Nothing is backed up if the files the store doesn't have yet are larger than this together.
    pub size_limit: u64,
}

/// Root index, path, hash and size.
#[derive(Debug, Deserialize)]
pub struct FileToBackUp(pub usize, pub String, pub u64, pub u64);

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BackedUp {
    /// The files the store didn't have.
    pub hashes: Vec<u64>,
    pub total_size: u64,
    /// They are over the size limit, so nothing was stored.
    pub too_large: bool,
}

/// Puts files of the game folder that the store doesn't have into the store. Either all of them or none.
pub fn back_up(store: &FileStore, request: &BackUpRequest) -> Result<BackedUp, ScanError> {
    let mut seen = HashSet::new();
    let new: Vec<&FileToBackUp> = request
        .files
        .iter()
        .filter(|file| seen.insert(file.2) && !store.have(file.2))
        .collect();
    let hashes: Vec<u64> = new.iter().map(|file| file.2).collect();
    let total_size = new.iter().map(|file| file.3).sum();
    let too_large = total_size > request.size_limit;
    if !too_large {
        let sources = on_disk(
            &request.roots,
            new.iter().map(|f| (f.0, f.1.as_str())),
            &HashSet::new(),
        )?;
        let files: Vec<(u64, PathBuf)> = hashes.iter().copied().zip(sources).collect();
        store.add(&files, false, &AtomicBool::new(false))?;
    }
    Ok(BackedUp {
        hashes,
        total_size,
        too_large,
    })
}

/// What to change in the game folder.
#[derive(Debug, Deserialize)]
pub struct ApplyRequest {
    pub roots: Vec<String>,
    /// Deleted first. A file that is replaced is in both lists.
    pub delete: Vec<Place>,
    pub extract: Vec<FileToExtract>,
}

/// Root index, path and hash.
#[derive(Debug, Deserialize)]
pub struct FileToExtract(pub usize, pub String, pub u64);

#[derive(Debug, Serialize)]
pub struct Applied {
    /// Last write time of every extracted file in .NET UTC ticks, in the order of the request.
    pub modified: Vec<i64>,
}

/// Deletes and extracts files. Either everything is changed or nothing, also when the app is killed half way: see
/// [`crate::folder_change`]. Progress counts the extracted and then the deleted files.
pub fn apply(
    store: &FileStore,
    request: &ApplyRequest,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<Applied, ScanError> {
    for FileToExtract(_, path, hash) in &request.extract {
        if !store.have_contents(*hash) {
            return Err(invalid(format!(
                "nothing was changed in the game folder, because the file store doesn't have {path} ({hash:016x})"
            )));
        }
    }

    let files_total = (request.delete.len() + request.extract.len()) as u64;
    let started = Instant::now();
    let next_report = AtomicU64::new(0);
    let report = |files_done: u64| {
        let now = started.elapsed().as_millis() as u64;
        let next = next_report.load(Ordering::Relaxed);
        let is_due = now >= next
            && next_report
                .compare_exchange(
                    next,
                    now + REPORT_INTERVAL,
                    Ordering::Relaxed,
                    Ordering::Relaxed,
                )
                .is_ok();
        if is_due {
            report(Progress {
                files_done,
                files_total,
                ..Progress::default()
            });
        }
    };

    let to_delete = on_disk(
        &request.roots,
        request.delete.iter().map(|f| (f.0, f.1.as_str())),
        &HashSet::new(),
    )?;
    // Without the deleted files, so that a replaced file gets the loadout's spelling
    let targets = on_disk(
        &request.roots,
        request.extract.iter().map(|f| (f.0, f.1.as_str())),
        &to_delete.iter().cloned().collect(),
    )?;
    let change = FolderChange::start(&store.folders()[0], &request.roots, &to_delete, &targets)?;
    let hashes = request.extract.iter().map(|f| f.2);
    let staged: Vec<(u64, PathBuf)> = hashes.zip(change.staged().map(PathBuf::from)).collect();
    store
        .extract(&staged, &AtomicBool::new(false), &|p| report(p.files_done))
        .map_err(|e| match e {
            StoreError::Failed(error) => error,
            missing => invalid(missing.to_string()),
        })?;
    let modified = staged
        .par_iter()
        .zip(&targets)
        .map(|((_, path), target)| finish(path, target))
        .collect::<Result<_, _>>()?;
    change.finish()?;
    Ok(Applied { modified })
}

/// Makes the extracted file at `path` executable if its final name, `target`, looks like a program's. Returns its last
/// write time.
#[cfg_attr(not(unix), allow(unused_variables))]
fn finish(path: &Path, target: &Path) -> Result<i64, ScanError> {
    let metadata = std::fs::metadata(path).map_err(|e| failed("read", path, e))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mut permissions = metadata.permissions();
        let mode = permissions.mode();
        if is_executable(target) && mode & 0o111 != 0o111 {
            permissions.set_mode(mode | 0o111);
            std::fs::set_permissions(path, permissions)
                .map_err(|e| failed("make executable:", path, e))?;
        }
    }
    let modified = metadata.modified().map_err(|e| failed("read", path, e))?;
    Ok(to_dotnet_ticks(modified))
}

#[cfg(unix)]
fn is_executable(path: &Path) -> bool {
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    // Unlike `Path::extension`, a name that starts with its only dot is all extension
    let extension = match name.rfind('.') {
        Some(dot) if dot + 1 < name.len() => name[dot..].to_lowercase(),
        _ => String::new(),
    };
    EXECUTABLE.contains(&extension.as_str())
}

/// Folders to tidy up after an apply.
#[derive(Debug, Deserialize)]
pub struct TidyRequest {
    pub roots: Vec<String>,
    /// Folders a file was deleted from.
    pub folders: Vec<Place>,
    /// Folders that hold files the app knows. They and the folders around them stay.
    pub used: Vec<Place>,
}

/// Deletes the folders that hold no known file any more, with everything in them (empty folders, and files the app
/// doesn't track, such as a mod's logs). A root is never deleted.
pub fn tidy(request: &TidyRequest) -> Result<(), ScanError> {
    let mut used: HashSet<(usize, String)> = HashSet::new();
    for Place(root, folder) in &request.used {
        for folder in with_parents(folder) {
            // The folders around it were added with it
            if !used.insert((*root, path_key(folder).into_owned())) {
                break;
            }
        }
    }

    // The highest unused folder around each deletion. By key, so that two spellings of one folder are one.
    let mut keys = HashSet::new();
    let mut unused = BTreeSet::new();
    for Place(root, folder) in &request.folders {
        let highest = with_parents(folder)
            .take_while(|folder| !used.contains(&(*root, path_key(folder).into_owned())))
            .last();
        if let Some(folder) = highest {
            if keys.insert((*root, path_key(folder).into_owned())) {
                unused.insert((*root, folder));
            }
        }
    }

    for path in on_disk(&request.roots, unused.into_iter(), &HashSet::new())? {
        match std::fs::remove_dir_all(&path) {
            Err(e) if e.kind() != ErrorKind::NotFound => {
                return Err(failed("delete the folder", &path, e))
            }
            _ => {}
        }
    }
    Ok(())
}

/// The folder and the folders around it, without the root.
fn with_parents(folder: &str) -> impl Iterator<Item = &str> {
    let first = Some(folder).filter(|folder| !folder.is_empty());
    std::iter::successors(first, |folder| {
        folder.rsplit_once('/').map(|(parent, _)| parent)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use xxhash_rust::xxh3::xxh3_64;

    struct Fixture {
        dir: tempfile::TempDir,
        store: FileStore,
    }

    impl Fixture {
        fn new(stored: &[&str]) -> Fixture {
            let dir = tempfile::tempdir().unwrap();
            std::fs::create_dir(dir.path().join("game")).unwrap();
            let (store, _) = FileStore::open(vec![dir.path().join("store")]).unwrap();
            let files: Vec<(u64, PathBuf)> = stored
                .iter()
                .enumerate()
                .map(|(i, text)| {
                    let path = dir.path().join(format!("{i}.in"));
                    std::fs::write(&path, text).unwrap();
                    (hash(text), path)
                })
                .collect();
            store.add(&files, true, &AtomicBool::new(false)).unwrap();
            Fixture { dir, store }
        }

        fn path(&self, path: &str) -> PathBuf {
            self.dir.path().join("game").join(path)
        }

        fn write(&self, path: &str, text: &str) {
            let path = self.path(path);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, text).unwrap();
        }

        fn read(&self, path: &str) -> String {
            std::fs::read_to_string(self.path(path)).unwrap()
        }

        fn roots(&self) -> Vec<String> {
            vec![self.path("").to_string_lossy().into_owned()]
        }

        fn apply(&self, delete: &[&str], extract: &[(&str, &str)]) -> Result<Applied, ScanError> {
            let request = ApplyRequest {
                roots: self.roots(),
                delete: places(delete),
                extract: extract
                    .iter()
                    .map(|(path, text)| FileToExtract(0, path.to_string(), hash(text)))
                    .collect(),
            };
            apply(&self.store, &request, &|_| {})
        }

        fn back_up(&self, files: &[(&str, &str)], size_limit: u64) -> Result<BackedUp, ScanError> {
            let files = files
                .iter()
                .map(|(path, text)| {
                    FileToBackUp(0, path.to_string(), hash(text), text.len() as u64)
                })
                .collect();
            let request = BackUpRequest {
                roots: self.roots(),
                files,
                size_limit,
            };
            back_up(&self.store, &request)
        }

        fn tidy(&self, folders: &[&str], used: &[&str]) {
            tidy(&TidyRequest {
                roots: self.roots(),
                folders: places(folders),
                used: places(used),
            })
            .unwrap()
        }
    }

    fn hash(text: &str) -> u64 {
        xxh3_64(text.as_bytes())
    }

    fn places(paths: &[&str]) -> Vec<Place> {
        paths.iter().map(|p| Place(0, p.to_string())).collect()
    }

    #[test]
    fn deletes_replaces_and_extracts() {
        let f = Fixture::new(&["new", "added"]);
        f.write("bin/gone.txt", "gone");
        f.write("bin/replaced.txt", "old");
        let applied = f
            .apply(
                &["bin/gone.txt", "bin/replaced.txt", "bin/never there.txt"],
                &[
                    ("bin/replaced.txt", "new"),
                    ("mods/a/added.txt", "added"),
                    ("empty.txt", ""),
                ],
            )
            .unwrap();

        assert!(!f.path("bin/gone.txt").exists());
        assert_eq!(f.read("bin/replaced.txt"), "new");
        assert_eq!(f.read("mods/a/added.txt"), "added");
        assert_eq!(f.read("empty.txt"), "");
        let modified = f.path("mods/a/added.txt").metadata().unwrap().modified();
        assert_eq!(applied.modified[1], to_dotnet_ticks(modified.unwrap()));
        assert_eq!(applied.modified.len(), 3);
    }

    #[test]
    fn changes_nothing_when_a_file_is_not_stored() {
        let f = Fixture::new(&["stored"]);
        f.write("old.txt", "old");
        let error = f
            .apply(&["old.txt"], &[("a.txt", "stored"), ("b.txt", "missing")])
            .unwrap_err();
        assert!(error.to_string().contains("b.txt"), "{error}");
        assert_eq!(f.read("old.txt"), "old");
        assert!(!f.path("a.txt").exists());
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn follows_the_spelling_on_disk() {
        let f = Fixture::new(&["new", "other"]);
        f.write("Mods/FILE.txt", "old");
        f.apply(
            &["mods/file.txt"],
            &[("mods/file.txt", "new"), ("mods/Sub/a", "other")],
        )
        .unwrap();
        assert!(!f.path("mods").exists());
        assert!(!f.path("Mods/FILE.txt").exists());
        assert_eq!(f.read("Mods/file.txt"), "new");
        assert_eq!(f.read("Mods/Sub/a"), "other");
    }

    #[cfg(unix)]
    #[test]
    fn makes_programs_executable() {
        use std::os::unix::fs::PermissionsExt;
        let f = Fixture::new(&["x"]);
        let names = ["run.SH", "tool", "tool.", "a.txt", ".config", "a.b/c.dll"];
        f.apply(&[], &names.map(|name| (name, "x"))).unwrap();
        let executable = names
            .map(|name| f.path(name).metadata().unwrap().permissions().mode() & 0o111 == 0o111);
        assert_eq!(executable, [true, true, true, false, false, false]);
    }

    #[test]
    fn reports_deleted_and_extracted_files_together() {
        let f = Fixture::new(&["new"]);
        f.write("old.txt", "old");
        let totals = std::sync::Mutex::new(Vec::new());
        let request = ApplyRequest {
            roots: f.roots(),
            delete: places(&["old.txt"]),
            extract: vec![FileToExtract(0, "new.txt".into(), hash("new"))],
        };
        apply(&f.store, &request, &|p| {
            totals.lock().unwrap().push((p.files_done, p.files_total))
        })
        .unwrap();
        assert_eq!(totals.lock().unwrap()[0], (0, 2));
    }

    #[test]
    fn puts_everything_back_when_a_file_cannot_be_written() {
        let f = Fixture::new(&["new"]);
        f.write("old.txt", "old");
        f.write("folder/file", "in the way");
        let error = f.apply(&["old.txt"], &[("old.txt", "new"), ("folder", "new")]);
        assert!(error.is_err());
        assert_eq!(f.read("old.txt"), "old");
        assert_eq!(f.read("folder/file"), "in the way");
    }

    #[test]
    fn nothing_leaves_the_game_folder() {
        let f = Fixture::new(&["new"]);
        f.write("old.txt", "old");
        std::fs::write(f.dir.path().join("mine"), "mine").unwrap();
        for request in [
            f.apply(&["old.txt"], &[("../evil", "new")]),
            f.apply(&["a/../../mine"], &[]),
        ] {
            assert!(request.is_err());
        }
        assert!(!f.dir.path().join("evil").exists());
        assert!(f.dir.path().join("mine").exists());
        assert_eq!(f.read("old.txt"), "old");
    }

    #[test]
    fn backs_up_what_the_store_does_not_have() {
        let f = Fixture::new(&["stored"]);
        for (path, text) in [("a", "stored"), ("b", "new"), ("c", "new")] {
            f.write(path, text);
        }
        let result = f
            .back_up(&[("a", "stored"), ("b", "new"), ("c", "new")], 3)
            .unwrap();
        assert_eq!(result.hashes, [hash("new")]);
        assert_eq!((result.total_size, result.too_large), (3, false));
        assert!(f.store.have(hash("new")));
    }

    #[test]
    fn backs_up_nothing_over_the_limit() {
        let f = Fixture::new(&[]);
        f.write("a", "four");
        let result = f.back_up(&[("a", "four")], 3).unwrap();
        assert!(result.too_large);
        assert!(!f.store.have(hash("four")));
    }

    #[test]
    fn a_file_that_changed_since_the_scan_is_not_backed_up() {
        let f = Fixture::new(&[]);
        f.write("a", "changed");
        assert!(f.back_up(&[("a", "scanned")], 100).is_err());
        assert!(!f.store.have(hash("scanned")));
    }

    #[test]
    fn deletes_the_highest_unused_folder() {
        let f = Fixture::new(&[]);
        f.write("mods/a/logs/a.log", "untracked");
        f.write("mods/b/file", "tracked");
        std::fs::create_dir_all(f.path("mods/a/x/y")).unwrap();
        std::fs::create_dir_all(f.path("other")).unwrap();
        f.tidy(&["mods/a/x/y", "MODS/a", "mods/b", "gone", ""], &["Mods/B"]);
        assert!(!f.path("mods/a").exists());
        assert!(f.path("mods/b/file").exists());
        assert!(f.path("other").exists(), "no file was deleted from it");
    }

    #[test]
    fn never_deletes_the_root() {
        let f = Fixture::new(&[]);
        f.write("a/b/c", "");
        f.tidy(&["a/b", ""], &[]);
        assert!(!f.path("a").exists());
        assert!(f.path("").exists());
    }
}
