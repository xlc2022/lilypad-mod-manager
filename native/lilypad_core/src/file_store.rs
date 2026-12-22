//! The app's file store: every mod file and backed up game file, kept by the hash of its contents in Nx archives.
//!
//! Archives are never changed. Storing files writes a new one, and [`FileStore::collect`] replaces an archive that
//! holds unused files with a smaller one. Which files are in use is the caller's business: only the database knows.
//!
//! Every method can be called from any thread. Reading and storing can overlap; `collect` waits for them and keeps
//! new ones out until it is done.

use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs::File;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, PoisonError, RwLock, RwLockReadGuard};
use std::time::SystemTime;

use rayon::prelude::*;
use serde::Serialize;
use walkdir::WalkDir;

use crate::fingerprint::{Progress, ScanError};
use crate::nx::{self, NxEntry, NxHeader, NxStream};
use crate::nx_write::{self, WriteFile};

/// xxHash3 of no bytes at all. Empty files needn't be stored to be read.
const EMPTY_FILE: u64 = 0x2D06_8005_38D3_94C2;

#[derive(Debug)]
pub enum StoreError {
    /// No archive has this file.
    Missing(u64),
    Failed(ScanError),
}

impl From<ScanError> for StoreError {
    fn from(error: ScanError) -> Self {
        StoreError::Failed(error)
    }
}

impl std::fmt::Display for StoreError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            StoreError::Missing(hash) => write!(f, "the file store doesn't have file {hash:016x}"),
            StoreError::Failed(error) => write!(f, "{error}"),
        }
    }
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

/// An archive that couldn't be read or made smaller. It is left as it is.
#[derive(Debug, Serialize)]
pub struct ArchiveProblem {
    pub path: String,
    pub error: String,
}

/// What [`FileStore::collect`] did.
#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Collected {
    /// Archives without any used file, deleted.
    pub archives_deleted: u64,
    /// Archives replaced with a smaller one.
    pub archives_repacked: u64,
    pub files_removed: u64,
    pub problems: Vec<ArchiveProblem>,
}

/// Where a file is stored.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Location {
    pub archive: String,
    pub size: u64,
}

struct Archive {
    path: PathBuf,
    size: u64,
    modified: SystemTime,
    /// Without the file names, which only repacking needs.
    header: NxHeader,
}

impl Archive {
    fn read(path: &Path) -> Result<Archive, ScanError> {
        let failed = |e: std::io::Error| invalid(format!("couldn't read {}: {e}", path.display()));
        let mut file = File::open(path).map_err(failed)?;
        let metadata = file.metadata().map_err(failed)?;
        let mut header = nx::read_header(&mut file, path)?;
        header.paths = Vec::new();
        Ok(Archive {
            path: path.to_path_buf(),
            size: metadata.len(),
            modified: metadata.modified().map_err(failed)?,
            header,
        })
    }
}

#[derive(Default)]
struct Index {
    /// By path, so that which archive a duplicate file is read from doesn't change from run to run.
    archives: BTreeMap<PathBuf, Arc<Archive>>,
    files: HashMap<u64, (Arc<Archive>, NxEntry)>,
}

impl Index {
    fn new(archives: BTreeMap<PathBuf, Arc<Archive>>) -> Index {
        let mut index = Index::default();
        for archive in archives.into_values() {
            index.add(archive);
        }
        index
    }

    fn add(&mut self, archive: Arc<Archive>) {
        for entry in &archive.header.entries {
            self.files.insert(entry.hash, (archive.clone(), *entry));
        }
        self.archives.insert(archive.path.clone(), archive);
    }
}

pub struct FileStore {
    /// New archives go into the first one.
    folders: Vec<PathBuf>,
    /// Shared while archives are read or written, exclusive while they are deleted.
    in_use: RwLock<()>,
    index: RwLock<Index>,
}

impl FileStore {
    /// Opens the store in `folders`, creating them if needed. Archives that can't be read are returned and left out,
    /// so that one damaged archive doesn't keep the app from starting.
    pub fn open(folders: Vec<PathBuf>) -> Result<(FileStore, Vec<ArchiveProblem>), ScanError> {
        if folders.is_empty() {
            return Err(invalid("the file store needs a folder"));
        }
        for folder in &folders {
            std::fs::create_dir_all(folder)
                .map_err(|e| invalid(format!("couldn't create {}: {e}", folder.display())))?;
        }
        let mut problems = delete_unfinished(&folders);
        let store = FileStore {
            folders,
            in_use: RwLock::new(()),
            index: RwLock::new(Index::default()),
        };
        problems.extend(store.reload()?);
        Ok((store, problems))
    }

    /// Looks for archives that were added, changed or removed outside this store.
    pub fn reload(&self) -> Result<Vec<ArchiveProblem>, ScanError> {
        let _exclusive = self.in_use.write().unwrap_or_else(PoisonError::into_inner);
        self.reload_locked()
    }

    fn reload_locked(&self) -> Result<Vec<ArchiveProblem>, ScanError> {
        let mut found = Vec::new();
        for folder in &self.folders {
            for item in WalkDir::new(folder) {
                let item =
                    item.map_err(|e| invalid(format!("couldn't list {}: {e}", folder.display())))?;
                let is_archive = item
                    .path()
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("nx"));
                if is_archive && item.file_type().is_file() {
                    let metadata = item.metadata().map_err(|e| {
                        invalid(format!("couldn't read {}: {e}", item.path().display()))
                    })?;
                    found.push((item.into_path(), metadata));
                }
            }
        }

        let known = std::mem::take(&mut self.write_index().archives);
        let read: Vec<Result<Arc<Archive>, ArchiveProblem>> = found
            .par_iter()
            .map(|(path, metadata)| {
                if let Some(archive) = known.get(path) {
                    let modified = metadata.modified().ok();
                    if archive.size == metadata.len() && Some(archive.modified) == modified {
                        return Ok(archive.clone());
                    }
                }
                Archive::read(path)
                    .map(Arc::new)
                    .map_err(|e| problem(path, e))
            })
            .collect();

        let mut archives = BTreeMap::new();
        let mut problems = Vec::new();
        for result in read {
            match result {
                Ok(archive) => {
                    archives.insert(archive.path.clone(), archive);
                }
                Err(problem) => problems.push(problem),
            }
        }
        *self.write_index() = Index::new(archives);
        Ok(problems)
    }

    fn write_index(&self) -> std::sync::RwLockWriteGuard<'_, Index> {
        self.index.write().unwrap_or_else(PoisonError::into_inner)
    }

    fn read_index(&self) -> RwLockReadGuard<'_, Index> {
        self.index.read().unwrap_or_else(PoisonError::into_inner)
    }

    fn share(&self) -> RwLockReadGuard<'_, ()> {
        self.in_use.read().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn have(&self, hash: u64) -> bool {
        self.read_index().files.contains_key(&hash)
    }

    /// Whether [`FileStore::extract`] can write this file: it is stored, or empty.
    pub fn have_contents(&self, hash: u64) -> bool {
        hash == EMPTY_FILE || self.have(hash)
    }

    pub fn locate(&self, hash: u64) -> Option<Location> {
        let index = self.read_index();
        let (archive, entry) = index.files.get(&hash)?;
        Some(Location {
            archive: archive.path.to_string_lossy().into_owned(),
            size: entry.decompressed_size,
        })
    }

    fn find(&self, hash: u64) -> Result<(Arc<Archive>, NxEntry), StoreError> {
        let index = self.read_index();
        index
            .files
            .get(&hash)
            .cloned()
            .ok_or(StoreError::Missing(hash))
    }

    /// Stores files in one new archive, each checked against its hash. With `deduplicate`, files the store already
    /// has are left out. Either all of them are stored or none.
    pub fn add(
        &self,
        files: &[(u64, PathBuf)],
        deduplicate: bool,
        cancel: &AtomicBool,
    ) -> Result<(), ScanError> {
        let _shared = self.share();
        let mut seen = HashSet::new();
        let files: Vec<WriteFile> = files
            .iter()
            .filter(|(hash, _)| seen.insert(*hash) && !(deduplicate && self.have(*hash)))
            .map(|(hash, source)| WriteFile {
                hash: *hash,
                source: source.clone(),
                name: format!("{hash:016X}"),
            })
            .collect();
        if files.is_empty() {
            return Ok(());
        }

        let path = self.new_archive_path(&self.folders[0]);
        nx_write::write(&path, &files, cancel)?;
        self.write_index().add(Arc::new(Archive::read(&path)?));
        Ok(())
    }

    /// The folders of the store. Journals of changes to a game folder are kept in the first one.
    pub fn folders(&self) -> &[PathBuf] {
        &self.folders
    }

    fn new_archive_path(&self, folder: &Path) -> PathBuf {
        folder.join(format!("{}.nx", uuid::Uuid::new_v4()))
    }

    /// Writes stored files to disk, creating their folders. Nothing is written if one of the files is missing from
    /// the store. A file that turns out to be damaged is an error and is not left on disk.
    pub fn extract(
        &self,
        files: &[(u64, PathBuf)],
        cancel: &AtomicBool,
        report: &(dyn Fn(Progress) + Sync),
    ) -> Result<(), StoreError> {
        let _shared = self.share();

        type Group = (Arc<Archive>, Vec<(NxEntry, PathBuf)>);
        let mut empty = Vec::new();
        let mut groups: BTreeMap<PathBuf, Group> = BTreeMap::new();
        for (hash, destination) in files {
            if *hash == EMPTY_FILE {
                empty.push(destination);
                continue;
            }
            let (archive, entry) = self.find(*hash)?;
            groups
                .entry(archive.path.clone())
                .or_insert_with(|| (archive, Vec::new()))
                .1
                .push((entry, destination.clone()));
        }

        let folders: HashSet<&Path> = files.iter().filter_map(|(_, to)| to.parent()).collect();
        for folder in folders {
            std::fs::create_dir_all(folder)
                .map_err(|e| invalid(format!("couldn't create {}: {e}", folder.display())))?;
        }
        for path in &empty {
            File::create(path)
                .map_err(|e| invalid(format!("couldn't write {}: {e}", path.display())))?;
        }

        let done = AtomicU64::new(empty.len() as u64);
        let report = |files_done| {
            report(Progress {
                files_done,
                files_total: files.len() as u64,
                ..Progress::default()
            })
        };
        report(empty.len() as u64);
        for (archive, files) in groups.values() {
            nx::extract(&archive.path, &archive.header, files, cancel, &|| {
                report(done.fetch_add(1, Ordering::Relaxed) + 1)
            })?;
        }
        Ok(())
    }

    /// Reads stored files into memory, in the order asked.
    pub fn read(&self, hashes: &[u64], cancel: &AtomicBool) -> Result<Vec<Vec<u8>>, StoreError> {
        let _shared = self.share();
        type Group = (Arc<Archive>, Vec<(usize, NxEntry)>);
        let mut groups: BTreeMap<PathBuf, Group> = BTreeMap::new();
        for (position, hash) in hashes.iter().enumerate() {
            if *hash != EMPTY_FILE {
                let (archive, entry) = self.find(*hash)?;
                groups
                    .entry(archive.path.clone())
                    .or_insert_with(|| (archive, Vec::new()))
                    .1
                    .push((position, entry));
            }
        }

        let mut result = vec![Vec::new(); hashes.len()];
        for (archive, wanted) in groups.values() {
            let entries: Vec<NxEntry> = wanted.iter().map(|(_, entry)| *entry).collect();
            let contents = nx::read(&archive.path, &archive.header, &entries, cancel)?;
            for ((position, _), bytes) in wanted.iter().zip(contents) {
                result[*position] = bytes;
            }
        }
        Ok(result)
    }

    /// Opens a stored file for reading at any position. It stays readable when its archive is deleted.
    pub fn stream(&self, hash: u64) -> Result<NxStream, StoreError> {
        let _shared = self.share();
        let (archive, entry) = self.find(hash)?;
        Ok(NxStream::open(&archive.path, &archive.header, &entry)?)
    }

    /// Deletes every stored file that isn't in `used`, and all but one copy of the ones stored twice. An archive that
    /// can't be read or repacked is left alone and returned.
    ///
    /// An archive is only deleted once its replacement is complete. If the app stops in between, files are stored
    /// twice until the next run.
    pub fn collect(&self, used: &HashSet<u64>) -> Result<Collected, ScanError> {
        let _exclusive = self.in_use.write().unwrap_or_else(PoisonError::into_inner);
        let mut collected = Collected {
            problems: self.reload_locked()?,
            ..Collected::default()
        };

        let index = self.read_index();
        let mut changes: Vec<(Arc<Archive>, HashSet<u64>)> = Vec::new();
        for archive in index.archives.values() {
            let mut all = HashSet::new();
            let mut keep = HashSet::new();
            for entry in &archive.header.entries {
                all.insert(entry.hash);
                let is_here = Arc::ptr_eq(&index.files[&entry.hash].0, archive);
                if is_here && used.contains(&entry.hash) {
                    keep.insert(entry.hash);
                }
            }
            if keep.len() < all.len() {
                changes.push((archive.clone(), keep));
            }
        }
        drop(index);
        if changes.is_empty() {
            return Ok(collected);
        }

        for (archive, keep) in changes {
            let removed = archive
                .header
                .entries
                .iter()
                .map(|e| e.hash)
                .collect::<HashSet<_>>()
                .len()
                - keep.len();
            match self.shrink(&archive, &keep) {
                Ok(()) => {
                    collected.files_removed += removed as u64;
                    if keep.is_empty() {
                        collected.archives_deleted += 1;
                    } else {
                        collected.archives_repacked += 1;
                    }
                }
                Err(e) => collected.problems.push(problem(&archive.path, e)),
            }
        }
        // Unreadable archives were listed by the first reload already.
        self.reload_locked()?;
        Ok(collected)
    }

    fn shrink(&self, archive: &Archive, keep: &HashSet<u64>) -> Result<(), ScanError> {
        let path = &archive.path;
        if !keep.is_empty() {
            let failed =
                |e: std::io::Error| invalid(format!("couldn't read {}: {e}", path.display()));
            let header = nx::read_header(&mut File::open(path).map_err(failed)?, path)?;
            let replacement = self.new_archive_path(path.parent().unwrap_or(&self.folders[0]));
            nx_write::repack(path, &header, keep, &replacement, &AtomicBool::new(false))?;
        }
        std::fs::remove_file(path)
            .map_err(|e| invalid(format!("couldn't delete {}: {e}", path.display())))
    }
}

/// Whether this is the folder in which the app keeps files while it stores them (`NxFileStore.BackupFiles`).
fn is_staging_folder(item: &walkdir::DirEntry) -> bool {
    let name = item.file_name().to_string_lossy();
    let id = name.strip_prefix("staging-").unwrap_or_default();
    item.file_type().is_dir() && id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit())
}

/// Deletes what was left when the app was killed while it stored files.
fn delete_unfinished(folders: &[PathBuf]) -> Vec<ArchiveProblem> {
    let ending = format!(".nx{}", nx_write::UNFINISHED);
    folders
        .iter()
        // A folder that can't be listed is reported when the archives are looked for
        .flat_map(|folder| WalkDir::new(folder).max_depth(1).into_iter())
        .filter_map(Result::ok)
        .filter_map(|item| {
            let is_archive = item.file_name().to_string_lossy().ends_with(&ending);
            let deleted = if is_staging_folder(&item) {
                std::fs::remove_dir_all(item.path())
            } else if is_archive && item.file_type().is_file() {
                std::fs::remove_file(item.path())
            } else {
                Ok(())
            };
            let error = deleted.err()?;
            Some(problem(
                item.path(),
                invalid(format!("couldn't delete it: {error}")),
            ))
        })
        .collect()
}

fn problem(path: &Path, error: ScanError) -> ArchiveProblem {
    ArchiveProblem {
        path: path.to_string_lossy().into_owned(),
        error: error.to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    static NEVER: AtomicBool = AtomicBool::new(false);

    struct Fixture {
        dir: tempfile::TempDir,
        store: FileStore,
    }

    impl Fixture {
        fn new() -> Fixture {
            let dir = tempfile::tempdir().unwrap();
            let (store, problems) = FileStore::open(vec![dir.path().join("store")]).unwrap();
            assert!(problems.is_empty());
            Fixture { dir, store }
        }

        fn add(&self, contents: &[&str], deduplicate: bool) -> Result<(), ScanError> {
            let files: Vec<(u64, PathBuf)> = contents
                .iter()
                .map(|text| {
                    let path = self.dir.path().join(format!("{:x}.in", hash(text)));
                    std::fs::write(&path, text).unwrap();
                    (hash(text), path)
                })
                .collect();
            self.store.add(&files, deduplicate, &NEVER)
        }

        fn archives(&self) -> Vec<PathBuf> {
            let mut paths: Vec<PathBuf> = std::fs::read_dir(self.dir.path().join("store"))
                .unwrap()
                .map(|e| e.unwrap().path())
                .collect();
            paths.sort();
            paths
        }

        fn text(&self, text: &str) -> Result<String, StoreError> {
            let mut contents = self.store.read(&[hash(text)], &NEVER)?;
            Ok(String::from_utf8(contents.remove(0)).unwrap())
        }
    }

    fn hash(text: &str) -> u64 {
        xxhash_rust::xxh3::xxh3_64(text.as_bytes())
    }

    fn used(contents: &[&str]) -> HashSet<u64> {
        contents.iter().map(|text| hash(text)).collect()
    }

    #[test]
    fn stores_and_reads_files() {
        let f = Fixture::new();
        f.add(&["one", "two", "one"], false).unwrap();
        f.add(&["two", "three"], true).unwrap();
        f.add(&["three"], true).unwrap();
        assert_eq!(f.archives().len(), 2);
        assert_eq!(hash(""), EMPTY_FILE);
        for text in ["one", "two", "three", ""] {
            assert_eq!(f.text(text).unwrap(), text);
        }
        assert!(f.store.have(hash("three")));
        assert!(!f.store.have(hash("four")));
        assert_eq!(f.store.locate(hash("three")).unwrap().size, 5);

        // A new instance finds the same files
        let (again, _) = FileStore::open(vec![f.dir.path().join("store")]).unwrap();
        assert!(again.have(hash("one")) && again.have(hash("three")));
    }

    #[test]
    fn opening_deletes_what_was_never_finished() {
        let f = Fixture::new();
        f.add(&["one"], false).unwrap();
        let archive = f.archives().remove(0);
        let folder = archive.parent().unwrap();
        std::fs::write(folder.join("0a1b.nx.writing"), "cut o").unwrap();
        std::fs::write(folder.join("notes.writing"), "someone else's").unwrap();
        let staging = folder.join("staging-0123456789abcdef0123456789abcdef");
        std::fs::create_dir(&staging).unwrap();
        std::fs::write(staging.join("0a1b"), "cut o").unwrap();

        let (again, problems) = FileStore::open(vec![folder.to_path_buf()]).unwrap();
        assert!(problems.is_empty());
        assert!(again.have(hash("one")));
        assert_eq!(f.archives().len(), 2);
        assert!(folder.join("notes.writing").exists());
    }

    #[test]
    fn extracts_all_files_or_reports_the_missing_one() {
        let f = Fixture::new();
        f.add(&["one", "two"], false).unwrap();
        let to = |name: &str| f.dir.path().join("out").join(name);
        let files = [
            (hash("one"), to("a/one")),
            (hash("two"), to("two")),
            (hash("one"), to("b/again")),
            (hash(""), to("c/empty")),
        ];
        let last = AtomicU64::new(0);
        f.store
            .extract(&files, &NEVER, &|p| {
                assert_eq!(p.files_total, 4);
                last.fetch_max(p.files_done, Ordering::Relaxed);
            })
            .unwrap();
        assert_eq!(last.into_inner(), 4);
        for (file, text) in files.iter().zip(["one", "two", "one", ""]) {
            assert_eq!(std::fs::read_to_string(&file.1).unwrap(), text);
        }

        std::fs::remove_dir_all(f.dir.path().join("out")).unwrap();
        let files = [(hash("one"), to("one")), (hash("nope"), to("nope"))];
        let error = f.store.extract(&files, &NEVER, &|_| {}).unwrap_err();
        assert!(matches!(error, StoreError::Missing(h) if h == hash("nope")));
        assert!(!f.dir.path().join("out").exists());
    }

    #[test]
    fn collecting_removes_only_unused_files() {
        let f = Fixture::new();
        f.add(&["one", "two", "three"], false).unwrap();
        f.add(&["four"], false).unwrap();
        f.add(&["five"], false).unwrap();
        let before = f.archives();

        let result = f
            .store
            .collect(&used(&["one", "two", "three", "four", "five", "other"]))
            .unwrap();
        assert_eq!(result.files_removed, 0);
        assert_eq!(f.archives(), before);

        let result = f.store.collect(&used(&["one", "three", "five"])).unwrap();
        assert_eq!(
            (
                result.archives_deleted,
                result.archives_repacked,
                result.files_removed
            ),
            (1, 1, 2)
        );
        assert!(result.problems.is_empty());
        assert_eq!(f.archives().len(), 2);
        for text in ["one", "three", "five"] {
            assert_eq!(f.text(text).unwrap(), text);
        }
        assert!(!f.store.have(hash("two")) && !f.store.have(hash("four")));
    }

    #[test]
    fn collecting_keeps_one_copy_of_a_file_stored_twice() {
        let f = Fixture::new();
        f.add(&["one", "two"], false).unwrap();
        f.add(&["one"], false).unwrap();
        f.add(&["one", "three"], false).unwrap();
        f.store.collect(&used(&["one", "two", "three"])).unwrap();
        let copies = f
            .archives()
            .iter()
            .flat_map(|path| Archive::read(path).unwrap().header.entries)
            .filter(|e| e.hash == hash("one"))
            .count();
        assert_eq!(copies, 1);
        for text in ["one", "two", "three"] {
            assert_eq!(f.text(text).unwrap(), text);
        }
    }

    #[test]
    fn a_damaged_archive_is_reported_and_kept() {
        let f = Fixture::new();
        f.add(&["one"], false).unwrap();
        let damaged = f.dir.path().join("store/damaged.nx");
        std::fs::write(&damaged, b"NXUS and nothing else").unwrap();
        assert_eq!(f.store.reload().unwrap().len(), 1);
        let result = f.store.collect(&HashSet::new()).unwrap();
        assert_eq!(result.problems.len(), 1);
        assert_eq!(Path::new(&result.problems[0].path), damaged);
        assert_eq!(f.archives(), [damaged]);
    }

    #[test]
    fn a_file_is_readable_while_its_archive_is_deleted() {
        let f = Fixture::new();
        f.add(&["one"], false).unwrap();
        let mut stream = f.store.stream(hash("one")).unwrap();
        f.store.collect(&HashSet::new()).unwrap();
        assert!(matches!(
            f.store.stream(hash("one")),
            Err(StoreError::Missing(_))
        ));
        let mut buffer = [0; 8];
        assert_eq!(stream.read_at(0, &mut buffer).unwrap(), 3);
        assert_eq!(&buffer[..3], b"one");
    }

    #[test]
    fn using_the_store_while_it_is_cleaned_up_never_fails() {
        let f = Fixture::new();
        let keep: Vec<String> = (0..40).map(|i| format!("keep {i}")).collect();
        let drop: Vec<String> = (0..40).map(|i| format!("drop {i}")).collect();
        for (a, b) in keep.iter().zip(&drop) {
            f.add(&[a, b], false).unwrap();
        }
        let kept = keep.iter().map(|text| hash(text)).collect();
        std::thread::scope(|scope| {
            for _ in 0..3 {
                scope.spawn(|| {
                    for _ in 0..5 {
                        for text in &keep {
                            assert_eq!(f.text(text).unwrap(), *text);
                        }
                    }
                });
            }
            scope.spawn(|| f.store.collect(&kept).unwrap());
        });
        assert_eq!(f.archives().len(), 40);
        assert!(!f.store.have(hash("drop 0")));
    }
}
