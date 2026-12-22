//! Changes many files of a game folder so that either all of them change or none.
//!
//! New files are written under temporary names first, so a full disk or a damaged archive changes nothing. Only then
//! are the old files moved aside and the new ones given their names, which is quick. A journal in the file store says
//! what is under way: if the app is killed or the computer loses power, [`recover`] puts the folder back before the
//! app looks at it again. Without that, a cut-off mod file would be taken for a change the user made.

use std::collections::{BTreeSet, HashSet};
use std::fs::{File, Metadata};
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, PoisonError};

#[cfg(not(target_os = "linux"))]
use rayon::prelude::*;
use serde::{Deserialize, Serialize};

use crate::fingerprint::{to_dotnet_ticks, ScanError};

const PREFIX: &str = ".lilypad-";
const NEW: &str = "-new";
const OLD: &str = "-old";

/// Journals of changes this process is making right now. They are not left-overs.
static RUNNING: Mutex<BTreeSet<PathBuf>> = Mutex::new(BTreeSet::new());

fn failed(what: &str, path: &Path, error: std::io::Error) -> ScanError {
    ScanError::Invalid(format!("couldn't {what} {}: {error}", path.display()))
}

fn nothing_changed(why: String) -> ScanError {
    ScanError::Invalid(format!(
        "nothing was changed in the game folder, because {why}"
    ))
}

/// Whether a file name is one of the temporary names used here. Scans leave such files out.
pub fn is_temporary(name: &str) -> bool {
    name.strip_prefix(PREFIX)
        .and_then(|rest| rest.strip_suffix(NEW).or_else(|| rest.strip_suffix(OLD)))
        .is_some_and(|number| !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit()))
}

/// The calls that change the disk. Tests cut them off after any number of them, as killing the app would.
mod disk {
    use std::fs::File;
    use std::io::{Result, Write};
    use std::path::Path;

    #[cfg(test)]
    thread_local! {
        pub static CALLS_LEFT: std::cell::Cell<usize> = const { std::cell::Cell::new(usize::MAX) };
    }

    fn check() -> Result<()> {
        #[cfg(test)]
        {
            let left = CALLS_LEFT.get();
            if left == 0 {
                return Err(std::io::Error::other("cut off"));
            }
            CALLS_LEFT.set(left - 1);
        }
        Ok(())
    }

    pub fn rename(from: &Path, to: &Path) -> Result<()> {
        check()?;
        std::fs::rename(from, to)
    }

    pub fn remove_file(path: &Path) -> Result<()> {
        check()?;
        std::fs::remove_file(path)
    }

    pub fn remove_dir(path: &Path) -> Result<()> {
        check()?;
        std::fs::remove_dir(path)
    }

    pub fn remove_dir_all(path: &Path) -> Result<()> {
        check()?;
        std::fs::remove_dir_all(path)
    }

    pub fn create_dir_all(path: &Path) -> Result<()> {
        check()?;
        std::fs::create_dir_all(path)
    }

    /// Writes to the end of a file, and returns once that is on the disk.
    pub fn append(mut file: File, text: &[u8]) -> Result<()> {
        check()?;
        file.write_all(text)?;
        file.sync_all()
    }
}

/// A file, and where it is kept until the change is complete.
#[derive(Debug, Serialize, Deserialize)]
struct Moved {
    path: PathBuf,
    kept: PathBuf,
}

#[derive(Debug, Serialize, Deserialize)]
struct Journal {
    /// The game's folders that existed before the change.
    roots: Vec<PathBuf>,
    /// Files to delete or replace.
    old: Vec<Moved>,
    /// Files to add.
    new: Vec<Moved>,
    /// Folders that don't exist yet, outer ones first.
    folders: Vec<PathBuf>,
}

/// Tells whether a file is still the same: its size, and its last write time in .NET ticks.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
struct Stamp(u64, i64);

impl Stamp {
    fn of(metadata: &Metadata, path: &Path) -> Result<Stamp, ScanError> {
        let modified = metadata.modified().map_err(|e| failed("read", path, e))?;
        Ok(Stamp(metadata.len(), to_dotnet_ticks(modified)))
    }

    /// Whether this is the file that `path` is now. Some file systems round the times they keep, by up to 2 seconds.
    fn is_at(&self, path: &Path) -> Result<bool, ScanError> {
        let Some(found) = look(path)?.filter(Metadata::is_file) else {
            return Ok(false);
        };
        let now = Stamp::of(&found, path)?;
        Ok(now.0 == self.0 && now.1.abs_diff(self.1) <= 2 * 10_000_000)
    }
}

/// How far a change got. Each step is appended to the journal before it begins.
#[derive(Debug)]
enum Step {
    /// New files are written under temporary names. Also when a change is undone, once no new file is in its place.
    Staging,
    /// Old files are moved aside, then new ones (with these stamps) get their final names.
    Placing(Vec<Stamp>),
    /// Every file has its final name; only the old ones are still to be deleted.
    Complete,
}

const STAGING: &str = "staging";
const PLACING: &str = "placing ";
const COMPLETE: &str = "complete";

impl Step {
    fn write(&self, journal: &Path) -> Result<(), ScanError> {
        let line = match self {
            Step::Staging => STAGING.to_string(),
            Step::Placing(stamps) => {
                let json = serde_json::to_string(stamps).map_err(std::io::Error::from);
                PLACING.to_string() + &json.map_err(|e| failed("write", journal, e))?
            }
            Step::Complete => COMPLETE.to_string(),
        };
        File::options()
            .append(true)
            .open(journal)
            .and_then(|file| disk::append(file, format!("\n{line}").as_bytes()))
            .map_err(|e| failed("write", journal, e))
    }

    /// `None` if the line was cut off while it was written, so that the step didn't begin.
    fn read(line: &[u8]) -> Option<Step> {
        match std::str::from_utf8(line).ok()? {
            STAGING => Some(Step::Staging),
            COMPLETE => Some(Step::Complete),
            line => serde_json::from_str(line.strip_prefix(PLACING)?)
                .ok()
                .map(Step::Placing),
        }
    }
}

/// A change of a game folder. Write the new files to [`FolderChange::staged`], then call [`FolderChange::finish`].
/// Dropping it before that undoes everything.
pub struct FolderChange {
    journal: Journal,
    path: PathBuf,
    step: Step,
    /// What was in the place of each old file at the start.
    before: Vec<Option<Stamp>>,
}

impl FolderChange {
    /// Prepares to delete `delete` and to create `create` in `roots`. `journals` is the folder the journal is kept in.
    pub fn start(
        journals: &Path,
        roots: &[String],
        delete: &[PathBuf],
        create: &[PathBuf],
    ) -> Result<FolderChange, ScanError> {
        let roots: Vec<PathBuf> = roots.iter().map(PathBuf::from).collect();
        let created: HashSet<&Path> = create.iter().map(PathBuf::as_path).collect();
        let deleted: HashSet<&Path> = delete.iter().map(PathBuf::as_path).collect();
        // Not from 1: files an earlier change couldn't clean up yet can still have their names, and its journal means them
        let mut number = u64::from(uuid::Uuid::new_v4().as_fields().0) << 20;
        let mut keep = |path: &PathBuf, suffix: &str| {
            number += 1;
            Moved {
                path: path.clone(),
                kept: folder_for(path, &roots, &created).join(format!("{PREFIX}{number}{suffix}")),
            }
        };

        let mut seen = HashSet::new();
        let mut old: Vec<Moved> = Vec::new();
        for path in delete.iter().filter(|path| seen.insert(path.as_path())) {
            if look(path)?.is_some_and(|found| found.is_dir()) {
                let path = path.display();
                return Err(nothing_changed(format!("{path} is a folder now")));
            }
            old.push(keep(path, OLD));
        }
        // Something the app didn't expect is in the way of a new file
        for path in create.iter().filter(|path| seen.insert(path.as_path())) {
            match look(path)? {
                Some(found) if found.is_dir() => clear_folder(path, &deleted)?,
                Some(_) => old.push(keep(path, OLD)),
                None => {}
            }
        }
        let new: Vec<Moved> = create.iter().map(|path| keep(path, NEW)).collect();
        let before = old
            .iter()
            .map(|file| stamp(&file.path))
            .collect::<Result<_, _>>()?;

        let mut folders = BTreeSet::new();
        for path in create {
            let mut folder = path.parent();
            while let Some(missing) = folder.filter(|folder| !folder.is_dir()) {
                if !folders.insert(missing.to_path_buf()) {
                    break;
                }
                folder = missing.parent();
            }
        }

        let change = FolderChange {
            path: journals.join(format!("apply-{}.journal", uuid::Uuid::new_v4())),
            journal: Journal {
                roots: roots.into_iter().filter(|root| root.is_dir()).collect(),
                old,
                new,
                folders: folders.into_iter().collect(),
            },
            step: Step::Staging,
            before,
        };
        running().insert(change.path.clone());
        change.save()?;
        Ok(change)
    }

    /// Where to write the new files, in the order they were asked for.
    pub fn staged(&self) -> impl Iterator<Item = &Path> {
        self.journal.new.iter().map(|file| file.kept.as_path())
    }

    /// Puts every file in its place. Undoes the whole change if that fails.
    pub fn finish(mut self) -> Result<(), ScanError> {
        self.check_unchanged()?;
        self.flush()?;
        let stamps = self.staged().map(|path| {
            let metadata = std::fs::metadata(path).map_err(|e| failed("read", path, e))?;
            Stamp::of(&metadata, path)
        });
        let stamps = stamps.collect::<Result<_, ScanError>>()?;
        self.begin(Step::Placing(stamps))?;
        for file in &self.journal.old {
            match disk::rename(&file.path, &file.kept) {
                Err(e) if !is_absent(&e) => return Err(failed("replace or delete", &file.path, e)),
                _ => {}
            }
        }
        for path in self.journal.new.iter().map(|file| &file.path) {
            if path.is_dir() {
                clear_folder(path, &HashSet::new())?;
            }
            if let Some(folder) = path.parent().filter(|folder| !folder.is_dir()) {
                disk::create_dir_all(folder).map_err(|e| failed("create", folder, e))?;
            }
        }
        for file in &self.journal.new {
            disk::rename(&file.kept, &file.path).map_err(|e| failed("write", &file.path, e))?;
        }
        flush_names(&self.journal)?;
        self.begin(Step::Complete)?;
        // An old file that is in use can stay for now: scans skip it, and the journal says to delete it later
        if clean_up(&self.journal).is_ok() {
            remove(&self.path)?;
        }
        Ok(())
    }

    /// Writing the new files can take minutes, in which the game or the user can change something.
    fn check_unchanged(&self) -> Result<(), ScanError> {
        let changed = |path: &Path| {
            let path = path.display();
            nothing_changed(format!(
                "{path} was changed by something else meanwhile. Try again"
            ))
        };
        let mut old = HashSet::new();
        for (file, before) in self.journal.old.iter().zip(&self.before) {
            if stamp(&file.path)? != *before {
                return Err(changed(&file.path));
            }
            old.insert(&file.path);
        }
        for file in self.journal.new.iter().filter(|f| !old.contains(&f.path)) {
            if look(&file.path)?.is_some_and(|found| !found.is_dir()) {
                return Err(changed(&file.path));
            }
        }
        Ok(())
    }

    fn begin(&mut self, step: Step) -> Result<(), ScanError> {
        step.write(&self.path)?;
        self.step = step;
        Ok(())
    }

    fn save(&self) -> Result<(), ScanError> {
        let json = serde_json::to_vec(&self.journal).map_err(|e| {
            ScanError::Invalid(format!("couldn't write {}: {e}", self.path.display()))
        })?;
        let unfinished = self.path.with_extension(UNFINISHED_JOURNAL);
        File::create(&unfinished)
            .and_then(|file| disk::append(file, &json))
            .and_then(|()| disk::rename(&unfinished, &self.path))
            .and_then(|()| sync_folder(&self.path))
            .map_err(|e| failed("write", &self.path, e))
    }

    /// Makes sure that the new files' contents are on the disk before anything is renamed.
    fn flush(&self) -> Result<(), ScanError> {
        #[cfg(target_os = "linux")]
        return sync_disks(&self.journal);
        #[cfg(not(target_os = "linux"))]
        self.journal.new.par_iter().try_for_each(|file| {
            File::options()
                .write(true)
                .open(&file.kept)
                .and_then(|opened| opened.sync_all())
                .map_err(|e| failed("write", &file.kept, e))
        })
    }
}

impl Drop for FolderChange {
    fn drop(&mut self) {
        // If this can't be undone now, the journal stays for the next `recover`
        if !matches!(self.step, Step::Complete)
            && undo(&self.path, &self.journal, &self.step).is_ok()
        {
            let _ = remove(&self.path);
        }
        running().remove(&self.path);
    }
}

const JOURNAL: &str = "journal";
const UNFINISHED_JOURNAL: &str = "journal-new";

fn running() -> std::sync::MutexGuard<'static, BTreeSet<PathBuf>> {
    RUNNING.lock().unwrap_or_else(PoisonError::into_inner)
}

fn sync_folder(file: &Path) -> std::io::Result<()> {
    #[cfg(unix)]
    if let Some(folder) = file.parent() {
        File::open(folder)?.sync_all()?;
    }
    #[cfg(not(unix))]
    let _ = file;
    Ok(())
}

/// Makes sure that the new names are on the disk before the journal says so. Windows can't flush names alone; [`undo`]
/// and [`complete`] cope with names it lost.
fn flush_names(journal: &Journal) -> Result<(), ScanError> {
    #[cfg(target_os = "linux")]
    sync_disks(journal)?;
    #[cfg(not(target_os = "linux"))]
    let _ = journal;
    Ok(())
}

/// Flushes the disks the change is on, each as a whole. That is much faster than thousands of single files.
#[cfg(target_os = "linux")]
fn sync_disks(journal: &Journal) -> Result<(), ScanError> {
    use std::os::fd::AsRawFd;
    use std::os::unix::fs::MetadataExt;
    let files = journal.new.iter().chain(&journal.old);
    let folders: BTreeSet<&Path> = files.filter_map(|file| file.kept.parent()).collect();
    let mut disks = HashSet::new();
    for folder in folders {
        let opened = match File::open(folder) {
            Err(e) if is_absent(&e) => continue,
            opened => opened.map_err(|e| failed("open", folder, e))?,
        };
        let disk = opened
            .metadata()
            .map_err(|e| failed("read", folder, e))?
            .dev();
        if disks.insert(disk) && unsafe { libc::syncfs(opened.as_raw_fd()) } != 0 {
            return Err(failed("write to", folder, std::io::Error::last_os_error()));
        }
    }
    Ok(())
}

/// Nothing has this name.
fn is_absent(error: &std::io::Error) -> bool {
    matches!(error.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory)
}

/// What has this name, if anything. Links are not followed.
fn look(path: &Path) -> Result<Option<Metadata>, ScanError> {
    match std::fs::symlink_metadata(path) {
        Ok(found) => Ok(Some(found)),
        Err(e) if is_absent(&e) => Ok(None),
        Err(e) => Err(failed("read", path, e)),
    }
}

fn stamp(path: &Path) -> Result<Option<Stamp>, ScanError> {
    look(path)?.map(|found| Stamp::of(&found, path)).transpose()
}

fn remove(path: &Path) -> Result<(), ScanError> {
    match disk::remove_file(path) {
        Err(e) if !is_absent(&e) => Err(failed("delete", path, e)),
        _ => Ok(()),
    }
}

/// The folder a file's temporary copy goes into: the closest one that exists and isn't itself replaced by a file. The
/// copy is then on the same disk as the file, so it can be renamed.
fn folder_for(path: &Path, roots: &[PathBuf], created: &HashSet<&Path>) -> PathBuf {
    let root = roots
        .iter()
        .filter(|root| path.starts_with(root))
        .max_by_key(|root| root.as_os_str().len());
    let mut best = None;
    for folder in path.ancestors().skip(1) {
        if created.contains(folder) {
            best = None;
        } else if best.is_none() && folder.is_dir() {
            best = Some(folder);
        }
        if root.is_some_and(|root| root == folder) {
            break;
        }
    }
    best.or(root.map(PathBuf::as_path))
        .unwrap_or(path)
        .to_path_buf()
}

/// Deletes a folder that is in the way of a file if nothing but empty folders (and files in `ignore`) is in it.
fn clear_folder(folder: &Path, ignore: &HashSet<&Path>) -> Result<(), ScanError> {
    let mut is_empty = true;
    for entry in walkdir::WalkDir::new(folder) {
        let entry = entry.map_err(|e| ScanError::Invalid(e.to_string()))?;
        if entry.file_type().is_dir() {
            continue;
        }
        is_empty = false;
        if !ignore.contains(entry.path()) {
            return Err(nothing_changed(format!(
                "{} has to become a file, but it is a folder with {} in it",
                folder.display(),
                entry.path().display()
            )));
        }
    }
    if is_empty {
        disk::remove_dir_all(folder).map_err(|e| failed("delete the folder", folder, e))?;
    }
    Ok(())
}

/// On a drive that isn't there now, every file would look as if it was already put back.
fn check_roots(journal: &Journal) -> Result<(), ScanError> {
    let is_touched = |root: &&PathBuf| {
        let mut files = journal.new.iter().chain(&journal.old);
        files.any(|file| file.path.starts_with(root))
    };
    let mut missing = journal.roots.iter().filter(|root| !root.is_dir());
    match missing.find(is_touched) {
        None => Ok(()),
        Some(root) => Err(ScanError::Invalid(format!(
            "the last change to {} was cut off and has to be undone, but the folder is missing",
            root.display()
        ))),
    }
}

/// Puts everything back as it was before the change. Can be repeated if it is cut off itself. A file that something
/// else put in the place of one of the change's files stays.
fn undo(path: &Path, journal: &Journal, step: &Step) -> Result<(), ScanError> {
    check_roots(journal)?;
    if let Step::Placing(stamps) = step {
        for (file, stamp) in journal.new.iter().zip(stamps) {
            // One that still has its temporary name was never placed
            if look(&file.kept)?.is_none() && stamp.is_at(&file.path)? {
                remove(&file.path)?;
            }
        }
        for folder in journal.folders.iter().rev() {
            // Not empty: something else was put there meanwhile
            let _ = disk::remove_dir(folder);
        }
        // From here on, a file in the place of a new one is an old one, or not from this change
        flush_names(journal)?;
        Step::Staging.write(path)?;
    }
    for file in journal.old.iter().rev() {
        if look(&file.kept)?.is_none() {
            continue;
        }
        if look(&file.path)?.is_some() {
            remove(&file.kept)?;
            continue;
        }
        if let Some(folder) = file.path.parent().filter(|folder| !folder.is_dir()) {
            disk::create_dir_all(folder).map_err(|e| failed("create", folder, e))?;
        }
        disk::rename(&file.kept, &file.path).map_err(|e| failed("restore", &file.path, e))?;
    }
    journal.new.iter().try_for_each(|file| remove(&file.kept))?;
    // The journal is deleted next
    flush_names(journal)
}

/// Does what is left of a complete change.
fn complete(journal: &Journal) -> Result<(), ScanError> {
    check_roots(journal)?;
    for file in &journal.new {
        // Its new name was lost with the power
        if look(&file.kept)?.is_some() {
            disk::rename(&file.kept, &file.path).map_err(|e| failed("write", &file.path, e))?;
        }
    }
    Ok(())
}

/// Deletes the old files of a complete change, as many as possible.
fn clean_up(journal: &Journal) -> Result<(), ScanError> {
    let results: Vec<_> = journal.old.iter().map(|file| remove(&file.kept)).collect();
    results.into_iter().collect()
}

/// Undoes changes in `roots` that were cut off, and tidies up after complete ones. `journals` are the folders the
/// journals can be in.
pub fn recover(journals: &[PathBuf], roots: &[String]) -> Result<(), ScanError> {
    let roots: HashSet<&Path> = roots.iter().map(Path::new).collect();
    let mut paths = Vec::new();
    for folder in journals {
        for entry in std::fs::read_dir(folder).map_err(|e| failed("read", folder, e))? {
            paths.push(entry.map_err(|e| failed("read", folder, e))?.path());
        }
    }
    for path in paths {
        let is_running = || running().contains(&path.with_extension(JOURNAL));
        let extension = path.extension().and_then(|e| e.to_str());
        if extension == Some(UNFINISHED_JOURNAL) && !is_running() {
            // Its change never began
            remove(&path)?;
        }
        if extension != Some(JOURNAL) || is_running() {
            continue;
        }
        let bytes = std::fs::read(&path).map_err(|e| failed("read", &path, e))?;
        let mut lines = bytes.split(|b| *b == b'\n');
        let journal: Journal = serde_json::from_slice(lines.next().unwrap_or_default())
            .map_err(|e| ScanError::Invalid(format!("{} is damaged: {e}", path.display())))?;
        if !journal.roots.iter().any(|r| roots.contains(r.as_path())) {
            continue;
        }
        let step = lines
            .filter_map(Step::read)
            .next_back()
            .unwrap_or(Step::Staging);
        if matches!(step, Step::Complete) {
            complete(&journal)?;
            // As in `finish`: one that is still in use stays until the next time
            if clean_up(&journal).is_ok() {
                remove(&path)?;
            }
        } else {
            undo(&path, &journal, &step)?;
            remove(&path)?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Fixture {
        dir: tempfile::TempDir,
    }

    impl Fixture {
        fn new() -> Fixture {
            let dir = tempfile::tempdir().unwrap();
            for name in ["game", "store"] {
                std::fs::create_dir(dir.path().join(name)).unwrap();
            }
            Fixture { dir }
        }

        fn path(&self, path: &str) -> PathBuf {
            self.dir.path().join("game").join(path)
        }

        fn write(&self, path: &str, text: &str) {
            let path = self.path(path);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, text).unwrap();
        }

        fn roots(&self) -> Vec<String> {
            vec![self.dir.path().join("game").to_str().unwrap().to_string()]
        }

        fn start(&self, delete: &[&str], create: &[&str]) -> Result<FolderChange, ScanError> {
            let paths = |paths: &[&str]| -> Vec<PathBuf> {
                paths.iter().map(|path| self.path(path)).collect()
            };
            let journals = self.dir.path().join("store");
            FolderChange::start(&journals, &self.roots(), &paths(delete), &paths(create))
        }

        /// Everything in the game folder, with the contents of the files.
        fn list(&self) -> Vec<(String, String)> {
            walkdir::WalkDir::new(self.path(""))
                .sort_by_file_name()
                .into_iter()
                .map(Result::unwrap)
                .filter(|entry| entry.file_type().is_file())
                .map(|entry| {
                    let path = entry.path().strip_prefix(self.path("")).unwrap();
                    let text = std::fs::read_to_string(entry.path()).unwrap();
                    (path.to_str().unwrap().replace('\\', "/"), text)
                })
                .collect()
        }

        fn recover(&self) {
            let journals = self.dir.path().join("store");
            recover(std::slice::from_ref(&journals), &self.roots()).unwrap();
            assert_eq!(std::fs::read_dir(journals).unwrap().count(), 0);
            for (path, _) in self.list() {
                assert!(!path.contains(PREFIX), "{path}");
            }
        }
    }

    fn write_staged(change: &FolderChange) {
        for path in change.staged() {
            std::fs::write(path, "new").unwrap();
        }
    }

    /// Leaves the change as if the app was killed.
    fn kill(change: FolderChange) {
        running().remove(&change.path);
        std::mem::forget(change);
    }

    const DELETE: [&str; 3] = ["bin/gone", "bin/replaced", "folder/file"];
    const CREATE: [&str; 4] = ["bin/replaced", "a/b/c", "unexpected", "folder"];

    fn filled() -> Fixture {
        let f = Fixture::new();
        for path in [
            "bin/gone",
            "bin/replaced",
            "folder/file",
            "unexpected",
            "kept",
        ] {
            f.write(path, "old");
        }
        f
    }

    #[test]
    fn changes_everything() {
        let f = filled();
        let change = f.start(&DELETE, &CREATE).unwrap();
        write_staged(&change);
        change.finish().unwrap();
        let texts = [
            ("a/b/c", "new"),
            ("bin/replaced", "new"),
            ("folder", "new"),
            ("kept", "old"),
            ("unexpected", "new"),
        ];
        assert_eq!(f.list(), texts.map(|(p, t)| (p.into(), t.into())));
        f.recover();
    }

    #[test]
    fn a_change_that_is_not_finished_is_undone() {
        let f = filled();
        let before = f.list();
        let change = f.start(&DELETE, &CREATE).unwrap();
        write_staged(&change);
        assert_ne!(f.list(), before);
        drop(change);
        assert_eq!(f.list(), before);
        f.recover();
    }

    #[test]
    fn a_change_that_fails_while_placing_is_undone() {
        let f = filled();
        let change = f.start(&DELETE, &CREATE).unwrap();
        write_staged(&change);
        // In the way of a new file, which shows only after the old files were moved aside
        f.write("a/b/c/d", "someone else's");
        let before: Vec<_> = f.list().into_iter().filter(|f| f.1 != "new").collect();
        assert!(change.finish().is_err());
        assert_eq!(f.list(), before);
        f.recover();
    }

    /// Runs `action`, and cuts it off after `calls` changes of the disk. Returns whether it got to its end.
    fn cut_off_after(calls: usize, action: impl FnOnce()) -> bool {
        disk::CALLS_LEFT.set(calls);
        action();
        disk::CALLS_LEFT.replace(usize::MAX) > 0
    }

    #[test]
    fn a_kill_at_any_point_leaves_all_or_nothing() {
        let before = filled().list();
        let after = {
            let f = filled();
            let change = f.start(&DELETE, &CREATE).unwrap();
            write_staged(&change);
            change.finish().unwrap();
            f.list()
        };
        let mut outcomes = HashSet::new();
        for calls in 0.. {
            // The recovery is cut off too, after every number of calls
            for recovery_calls in 0.. {
                let f = filled();
                let is_finished = cut_off_after(calls, || {
                    if let Ok(change) = f.start(&DELETE, &CREATE) {
                        write_staged(&change);
                        let _ = change.finish();
                    }
                });
                let is_recovered = cut_off_after(recovery_calls, || {
                    let _ = recover(&[f.dir.path().join("store")], &f.roots());
                });
                f.recover();
                let found = f.list();
                assert!(
                    found == before || found == after,
                    "cut off after {calls} and {recovery_calls} calls: {found:?}"
                );
                assert_eq!(f.path("a").exists(), found == after);
                outcomes.insert(found == after);
                if is_recovered {
                    if is_finished {
                        assert_eq!(outcomes.len(), 2);
                        return;
                    }
                    break;
                }
            }
        }
    }

    #[test]
    fn a_file_put_there_after_a_kill_stays() {
        for calls in 0.. {
            let f = filled();
            let is_finished = cut_off_after(calls, || {
                if let Ok(change) = f.start(&DELETE, &CREATE) {
                    write_staged(&change);
                    let _ = change.finish();
                }
            });
            for path in ["bin/replaced", "a/b/c", "bin/gone"] {
                f.write(path, "written by the user");
            }
            for _ in 0..2 {
                f.recover();
                for path in ["bin/replaced", "a/b/c", "bin/gone"] {
                    let text = std::fs::read_to_string(f.path(path)).unwrap();
                    assert_eq!(text, "written by the user", "{path} after {calls} calls");
                }
            }
            if is_finished {
                break;
            }
        }
    }

    #[test]
    fn nothing_is_lost_that_changes_while_writing() {
        for path in ["a/b/c", "bin/replaced", "bin/gone"] {
            let f = filled();
            let change = f.start(&DELETE, &CREATE).unwrap();
            write_staged(&change);
            f.write(path, "saved by the game");
            let error = change.finish().unwrap_err().to_string();
            assert!(error.contains("changed by something else"), "{error}");
            let text = std::fs::read_to_string(f.path(path)).unwrap();
            assert_eq!(text, "saved by the game");
            assert_eq!(
                f.list().len(),
                filled().list().len() + usize::from(path == "a/b/c")
            );
            f.recover();
        }
    }

    #[test]
    fn a_later_change_doesnt_reuse_temporary_names() {
        let f = filled();
        let names = |change: &FolderChange| -> HashSet<PathBuf> {
            let files = change.journal.old.iter().chain(&change.journal.new);
            files.map(|file| file.kept.clone()).collect()
        };
        let first = f.start(&DELETE, &CREATE).unwrap();
        let second = f.start(&DELETE, &CREATE).unwrap();
        assert!(names(&first).is_disjoint(&names(&second)));
    }

    #[test]
    fn a_game_folder_that_never_existed_does_not_block_the_recovery() {
        let f = filled();
        let before = f.list();
        let roots = [f.roots(), vec![f.path("../saves").to_str().unwrap().into()]].concat();
        let journals = [f.dir.path().join("store")];
        let mut change =
            FolderChange::start(&journals[0], &roots, &[f.path("bin/gone")], &[]).unwrap();
        change.begin(Step::Placing(Vec::new())).unwrap();
        let moved = &change.journal.old[0];
        std::fs::rename(&moved.path, &moved.kept).unwrap();
        kill(change);
        recover(&journals, &roots).unwrap();
        assert_eq!(f.list(), before);
    }

    #[cfg(unix)]
    #[test]
    fn a_link_to_a_folder_stays_a_link() {
        for calls in 0.. {
            let f = Fixture::new();
            let elsewhere = f.dir.path().join("elsewhere");
            std::fs::create_dir(&elsewhere).unwrap();
            std::os::unix::fs::symlink(&elsewhere, f.path("mods")).unwrap();
            f.write("mods/a", "old");
            let is_finished = cut_off_after(calls, || {
                if let Ok(change) = f.start(&["mods/a"], &["mods/a", "mods/b/c"]) {
                    write_staged(&change);
                    let _ = change.finish();
                }
            });
            f.recover();
            assert!(f.path("mods").is_symlink());
            let names: Vec<_> = std::fs::read_dir(&elsewhere).unwrap().collect();
            let text = std::fs::read_to_string(elsewhere.join("a")).unwrap();
            assert_eq!(names.len(), if text == "new" { 2 } else { 1 });
            if is_finished {
                assert_eq!(text, "new");
                break;
            }
        }
    }

    #[test]
    fn only_the_case_of_a_name_can_change() {
        for calls in 0.. {
            let f = Fixture::new();
            f.write("bin/FILE", "old");
            let is_finished = cut_off_after(calls, || {
                if let Ok(change) = f.start(&["bin/FILE"], &["bin/file"]) {
                    write_staged(&change);
                    let _ = change.finish();
                }
            });
            f.recover();
            let found = f.list();
            assert_eq!(found.len(), 1);
            let expected = if found[0].1 == "new" {
                "bin/file"
            } else {
                "bin/FILE"
            };
            assert!(found[0].0 == expected || cfg!(windows), "{found:?}");
            if is_finished {
                break;
            }
        }
    }

    #[test]
    fn recovers_from_a_kill_while_writing() {
        let f = filled();
        let before = f.list();
        let change = f.start(&DELETE, &CREATE).unwrap();
        std::fs::write(change.staged().next().unwrap(), "cut o").unwrap();
        kill(change);
        f.recover();
        assert_eq!(f.list(), before);
    }

    #[test]
    fn deletes_old_files_left_by_a_complete_change() {
        let f = filled();
        let mut change = f.start(&["bin/gone"], &[]).unwrap();
        change.begin(Step::Placing(Vec::new())).unwrap();
        let moved = &change.journal.old[0];
        std::fs::rename(&moved.path, &moved.kept).unwrap();
        change.begin(Step::Complete).unwrap();
        kill(change);
        f.recover();
        assert_eq!(f.list().len(), 4);
        assert!(!f.path("bin/gone").exists());
    }

    #[test]
    fn leaves_running_changes_and_other_games_alone() {
        let f = filled();
        let change = f.start(&DELETE, &CREATE).unwrap();
        write_staged(&change);
        let journals = [f.dir.path().join("store")];
        recover(&journals, &f.roots()).unwrap();
        assert!(change.staged().all(|path| path.exists()));
        kill(change);
        recover(&journals, &["/other".to_string()]).unwrap();
        assert_eq!(std::fs::read_dir(&journals[0]).unwrap().count(), 1);
        f.recover();
    }

    #[test]
    fn keeps_the_journal_while_the_game_folder_is_missing() {
        let f = filled();
        let before = f.list();
        let mut change = f.start(&["bin/gone"], &[]).unwrap();
        change.begin(Step::Placing(Vec::new())).unwrap();
        let moved = &change.journal.old[0];
        std::fs::rename(&moved.path, &moved.kept).unwrap();
        kill(change);

        let away = f.dir.path().join("away");
        std::fs::rename(f.path(""), &away).unwrap();
        assert!(recover(&[f.dir.path().join("store")], &f.roots()).is_err());
        std::fs::rename(&away, f.path("")).unwrap();
        f.recover();
        assert_eq!(f.list(), before);
    }

    #[test]
    fn a_folder_with_files_in_it_is_not_replaced() {
        let f = filled();
        let before = f.list();
        let error = f.start(&["kept"], &["bin"]).err().unwrap().to_string();
        assert!(error.contains("bin"), "{error}");
        assert_eq!(f.list(), before);
        f.recover();
    }

    #[test]
    fn an_empty_folder_is_replaced() {
        let f = Fixture::new();
        std::fs::create_dir_all(f.path("mod/sub")).unwrap();
        let change = f.start(&[], &["mod"]).unwrap();
        write_staged(&change);
        change.finish().unwrap();
        assert_eq!(f.list(), [("mod".to_string(), "new".to_string())]);
    }

    #[test]
    fn knows_its_temporary_names() {
        assert!(is_temporary(".lilypad-12-new") && is_temporary(".lilypad-1-old"));
        for name in [
            ".lilypad-new",
            ".lilypad-x-old",
            "lilypad-1-new",
            ".lilypad-1-new.txt",
        ] {
            assert!(!is_temporary(name), "{name}");
        }
    }
}
