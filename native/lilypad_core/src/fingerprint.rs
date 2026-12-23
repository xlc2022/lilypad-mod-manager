//! Same-setup fingerprint: a manifest of every file in a game folder (path, size, xxHash3) and one hash
//! over the whole manifest, so two machines can tell whether they run the same files.
//!
//! The app compares manifests to *warn* about differences; nothing here ever blocks a launch or an import.

use std::borrow::Cow;
use std::collections::{BTreeMap, HashMap};
use std::fs::File;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

use globset::{GlobBuilder, GlobSet, GlobSetBuilder};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use xxhash_rust::xxh3::{xxh3_64, Xxh3};

use crate::folder_change::is_temporary;
use crate::sync_plan::path_key;

/// Version of the manifest format written by [`scan`].
pub const FORMAT_VERSION: u32 = 1;

/// Domain prefix mixed into the fingerprint, so a format change can never produce an equal value by accident.
const FINGERPRINT_DOMAIN: &[u8] = b"lilypad-fingerprint-v2\0";

/// .NET `DateTime` ticks (100 ns since 0001-01-01) at the Unix epoch.
const DOTNET_TICKS_AT_UNIX_EPOCH: i64 = 621_355_968_000_000_000;

pub(crate) const READ_BUFFER_SIZE: usize = 1 << 20;

/// What to scan.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScanRequest {
    /// Folders to scan. Each one is named, and file paths in the manifest are relative to it.
    pub roots: Vec<Root>,
    /// Glob patterns of files to leave out, matched against `<root name>/<relative path>`, case-insensitively.
    /// `*` does not cross `/`; `**` does.
    #[serde(default)]
    pub exclude: Vec<String>,
    /// Hashes the caller already knows. A file whose size and modification time match an entry is not read again.
    #[serde(default)]
    pub cache: Vec<CacheEntry>,
    /// Number of files hashed at once. 0 picks a default.
    #[serde(default)]
    pub threads: usize,
}

/// A named folder.
#[derive(Debug, Clone, Deserialize)]
pub struct Root {
    pub name: String,
    pub path: String,
}

/// A hash the caller already knows.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CacheEntry {
    pub root: String,
    pub path: String,
    pub size: u64,
    /// Last write time in .NET UTC ticks.
    pub modified: i64,
    /// xxHash3-64 as 16 lowercase hex digits.
    pub hash: String,
}

/// The result of a scan.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub format_version: u32,
    /// xxHash3-64 over the file list, as 16 lowercase hex digits. The case of the paths makes no difference.
    pub fingerprint: String,
    pub file_count: u64,
    pub total_size: u64,
    /// Files, sorted by root then path (byte order).
    pub files: Vec<FileEntry>,
    /// Files that could not be read. They are not part of the fingerprint.
    #[serde(default)]
    pub skipped: Vec<SkippedEntry>,
}

/// One file in a manifest.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileEntry {
    pub root: String,
    /// Relative to the root, with `/` separators.
    pub path: String,
    pub size: u64,
    /// xxHash3-64 as 16 lowercase hex digits.
    pub hash: String,
}

/// A file that could not be read.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SkippedEntry {
    pub root: String,
    pub path: String,
    pub reason: String,
}

/// Differences between an expected manifest (e.g. from an export) and the one found on this machine.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Comparison {
    /// True when the fingerprints are equal.
    pub same: bool,
    pub expected_fingerprint: String,
    pub actual_fingerprint: String,
    /// In the expected manifest, not on this machine.
    pub missing: Vec<FileEntry>,
    /// On this machine, not in the expected manifest.
    pub extra: Vec<FileEntry>,
    /// On both, with different contents.
    pub changed: Vec<ChangedEntry>,
}

/// A file present in both manifests with different contents.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChangedEntry {
    pub root: String,
    pub path: String,
    pub expected_size: u64,
    pub expected_hash: String,
    pub actual_size: u64,
    pub actual_hash: String,
}

/// Why a scan stopped.
#[derive(Debug)]
pub enum ScanError {
    Cancelled,
    Invalid(String),
}

impl std::fmt::Display for ScanError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            ScanError::Cancelled => write!(f, "cancelled"),
            ScanError::Invalid(message) => write!(f, "{message}"),
        }
    }
}

/// Progress of a scan, in files and bytes.
#[derive(Debug, Clone, Copy, Default)]
pub struct Progress {
    pub files_done: u64,
    pub files_total: u64,
    pub bytes_done: u64,
    pub bytes_total: u64,
}

/// Formats a hash the way manifests store it.
pub fn hash_to_hex(hash: u64) -> String {
    format!("{hash:016x}")
}

fn parse_hex(hash: &str) -> Option<u64> {
    if hash.len() != 16 {
        return None;
    }
    u64::from_str_radix(hash, 16).ok()
}

pub(crate) fn to_dotnet_ticks(time: SystemTime) -> i64 {
    match time.duration_since(UNIX_EPOCH) {
        Ok(after) => {
            DOTNET_TICKS_AT_UNIX_EPOCH
                + (after.as_secs() as i64) * 10_000_000
                + (after.subsec_nanos() / 100) as i64
        }
        Err(before) => {
            let before = before.duration();
            DOTNET_TICKS_AT_UNIX_EPOCH
                - (before.as_secs() as i64) * 10_000_000
                - (before.subsec_nanos().div_ceil(100)) as i64
        }
    }
}

fn build_excludes(patterns: &[String]) -> Result<GlobSet, ScanError> {
    let mut builder = GlobSetBuilder::new();
    for pattern in patterns {
        let glob = GlobBuilder::new(pattern)
            .case_insensitive(true)
            .literal_separator(true)
            .backslash_escape(true)
            .build()
            .map_err(|e| ScanError::Invalid(format!("bad exclude pattern `{pattern}`: {e}")))?;
        builder.add(glob);
    }
    builder
        .build()
        .map_err(|e| ScanError::Invalid(format!("bad exclude patterns: {e}")))
}

struct Candidate {
    root: String,
    rel: String,
    full: PathBuf,
    size: u64,
    modified: Option<i64>,
}

pub(crate) fn relative_path(root: &Path, full: &Path) -> Result<String, String> {
    let rel = full
        .strip_prefix(root)
        .map_err(|_| "outside its root".to_string())?;
    let mut out = String::new();
    for component in rel.components() {
        let part = component
            .as_os_str()
            .to_str()
            .ok_or_else(|| "file name is not valid UTF-8".to_string())?;
        if !out.is_empty() {
            out.push('/');
        }
        out.push_str(part);
    }
    Ok(out)
}

pub(crate) fn hash_file(
    path: &Path,
    cancel: &AtomicBool,
    bytes_done: &AtomicU64,
) -> Result<u64, String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Xxh3::new();
    let mut buffer = vec![0u8; READ_BUFFER_SIZE];
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err("cancelled".into());
        }
        let read = match file.read(&mut buffer) {
            Ok(0) => break,
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.to_string()),
        };
        hasher.update(&buffer[..read]);
        bytes_done.fetch_add(read as u64, Ordering::Relaxed);
    }
    Ok(hasher.digest())
}

/// Files by root and path, matched the way the app matches paths ([`path_key`]): the spelling of a folder depends on
/// which mod was applied first on that machine. A case-sensitive disk can still hold two files with one key; the number
/// keeps them apart.
type FilesByKey<'a> = BTreeMap<(&'a str, Cow<'a, str>, usize), &'a FileEntry>;

fn by_key(files: &[FileEntry]) -> FilesByKey<'_> {
    let mut sorted: Vec<&FileEntry> = files.iter().collect();
    sorted.sort_by(|a, b| (&a.root, &a.path).cmp(&(&b.root, &b.path)));

    let mut result = FilesByKey::new();
    for file in sorted {
        let mut key = (file.root.as_str(), path_key(&file.path), 0);
        while result.contains_key(&key) {
            key.2 += 1;
        }
        result.insert(key, file);
    }
    result
}

/// Computes the fingerprint of a file list.
pub fn fingerprint_of(files: &[FileEntry]) -> String {
    let mut hasher = Xxh3::new();
    hasher.update(FINGERPRINT_DOMAIN);
    for ((root, key, _), file) in by_key(files) {
        hasher.update(root.as_bytes());
        hasher.update(&[0]);
        hasher.update(key.as_bytes());
        hasher.update(&[0]);
        hasher.update(&file.size.to_le_bytes());
        hasher.update(&parse_hex(&file.hash).unwrap_or(0).to_le_bytes());
    }
    hash_to_hex(hasher.digest())
}

/// Scans the folders in `request` and returns their manifest.
///
/// `report` is called now and then (at most about ten times a second, possibly from several threads) with progress.
pub fn scan(
    request: &ScanRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<Manifest, ScanError> {
    let excludes = build_excludes(&request.exclude)?;

    let mut seen_names = std::collections::HashSet::new();
    for root in &request.roots {
        if root.name.is_empty() || root.name.contains('/') || root.name.contains('\0') {
            return Err(ScanError::Invalid(format!("bad root name `{}`", root.name)));
        }
        if !seen_names.insert(root.name.as_str()) {
            return Err(ScanError::Invalid(format!(
                "root `{}` is listed twice",
                root.name
            )));
        }
        if !Path::new(&root.path).is_dir() {
            return Err(ScanError::Invalid(format!(
                "folder `{}` does not exist",
                root.path
            )));
        }
    }

    let cache: HashMap<(&str, &str), (u64, i64, u64)> = request
        .cache
        .iter()
        .filter_map(|c| {
            parse_hex(&c.hash)
                .map(|h| ((c.root.as_str(), c.path.as_str()), (c.size, c.modified, h)))
        })
        .collect();

    // 1. List the files.
    let mut candidates = Vec::new();
    let mut skipped = Vec::new();
    for root in &request.roots {
        let root_path = Path::new(&root.path);
        for entry in walkdir::WalkDir::new(root_path).follow_links(true) {
            if cancel.load(Ordering::Relaxed) {
                return Err(ScanError::Cancelled);
            }
            let entry = match entry {
                Ok(entry) => entry,
                Err(e) => {
                    let path = e
                        .path()
                        .and_then(|p| relative_path(root_path, p).ok())
                        .unwrap_or_default();
                    skipped.push(SkippedEntry {
                        root: root.name.clone(),
                        path,
                        reason: e.to_string(),
                    });
                    continue;
                }
            };
            if !entry.file_type().is_file() || entry.file_name().to_str().is_some_and(is_temporary)
            {
                continue;
            }
            let rel = match relative_path(root_path, entry.path()) {
                Ok(rel) => rel,
                Err(reason) => {
                    skipped.push(SkippedEntry {
                        root: root.name.clone(),
                        path: entry.path().to_string_lossy().into_owned(),
                        reason,
                    });
                    continue;
                }
            };
            if excludes.is_match(format!("{}/{}", root.name, rel)) {
                continue;
            }
            match entry.metadata() {
                Ok(metadata) => candidates.push(Candidate {
                    root: root.name.clone(),
                    rel,
                    full: entry.path().to_path_buf(),
                    size: metadata.len(),
                    modified: metadata.modified().ok().map(to_dotnet_ticks),
                }),
                Err(e) => skipped.push(SkippedEntry {
                    root: root.name.clone(),
                    path: rel,
                    reason: e.to_string(),
                }),
            }
        }
    }

    // 2. Hash them, reusing known hashes where size and modification time match.
    let files_total = candidates.len() as u64;
    let bytes_total: u64 = candidates.iter().map(|c| c.size).sum();
    let files_done = AtomicU64::new(0);
    let bytes_done = AtomicU64::new(0);
    let started = Instant::now();
    let last_report_ms = AtomicU64::new(0);
    let maybe_report = |force: bool| {
        let now = started.elapsed().as_millis() as u64;
        let last = last_report_ms.load(Ordering::Relaxed);
        if force
            || (now >= last + 100
                && last_report_ms
                    .compare_exchange(last, now, Ordering::Relaxed, Ordering::Relaxed)
                    .is_ok())
        {
            report(Progress {
                files_done: files_done.load(Ordering::Relaxed),
                files_total,
                bytes_done: bytes_done.load(Ordering::Relaxed),
                bytes_total,
            });
        }
    };
    maybe_report(true);

    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(request.threads)
        .build()
        .map_err(|e| ScanError::Invalid(format!("could not start worker threads: {e}")))?;

    let results: Vec<Result<FileEntry, SkippedEntry>> = pool.install(|| {
        candidates
            .par_iter()
            .map(|c| {
                let known = cache
                    .get(&(c.root.as_str(), c.rel.as_str()))
                    .filter(|(size, modified, _)| *size == c.size && Some(*modified) == c.modified)
                    .map(|(_, _, hash)| *hash);
                let hash = match known {
                    Some(hash) => {
                        bytes_done.fetch_add(c.size, Ordering::Relaxed);
                        Ok(hash)
                    }
                    None => hash_file(&c.full, cancel, &bytes_done),
                };
                files_done.fetch_add(1, Ordering::Relaxed);
                maybe_report(false);
                match hash {
                    Ok(hash) => Ok(FileEntry {
                        root: c.root.clone(),
                        path: c.rel.clone(),
                        size: c.size,
                        hash: hash_to_hex(hash),
                    }),
                    Err(reason) => Err(SkippedEntry {
                        root: c.root.clone(),
                        path: c.rel.clone(),
                        reason,
                    }),
                }
            })
            .collect()
    });

    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    maybe_report(true);

    let mut files = Vec::with_capacity(results.len());
    for result in results {
        match result {
            Ok(file) => files.push(file),
            Err(skip) => skipped.push(skip),
        }
    }
    files.sort_by(|a, b| {
        (a.root.as_bytes(), a.path.as_bytes()).cmp(&(b.root.as_bytes(), b.path.as_bytes()))
    });
    skipped.sort_by(|a, b| {
        (a.root.as_bytes(), a.path.as_bytes()).cmp(&(b.root.as_bytes(), b.path.as_bytes()))
    });

    Ok(Manifest {
        format_version: FORMAT_VERSION,
        fingerprint: fingerprint_of(&files),
        file_count: files.len() as u64,
        total_size: files.iter().map(|f| f.size).sum(),
        files,
        skipped,
    })
}

/// Lists the differences between `expected` and `actual`.
pub fn compare(expected: &Manifest, actual: &Manifest) -> Comparison {
    let expected_files = by_key(&expected.files);
    let actual_files = by_key(&actual.files);

    let mut missing = Vec::new();
    let mut changed = Vec::new();
    for (key, e) in &expected_files {
        match actual_files.get(key) {
            None => missing.push((*e).clone()),
            Some(a) if a.size != e.size || a.hash != e.hash => changed.push(ChangedEntry {
                root: e.root.clone(),
                path: e.path.clone(),
                expected_size: e.size,
                expected_hash: e.hash.clone(),
                actual_size: a.size,
                actual_hash: a.hash.clone(),
            }),
            Some(_) => {}
        }
    }
    let extra = actual_files
        .iter()
        .filter(|(key, _)| !expected_files.contains_key(*key))
        .map(|(_, a)| (*a).clone())
        .collect();

    // Recompute rather than trust the stored value, so an edited manifest can't claim to match.
    let expected_fingerprint = fingerprint_of(&expected.files);
    let actual_fingerprint = fingerprint_of(&actual.files);
    Comparison {
        same: expected_fingerprint == actual_fingerprint,
        expected_fingerprint,
        actual_fingerprint,
        missing,
        extra,
        changed,
    }
}

/// xxHash3-64 of a buffer, seed 0. Same function as `System.IO.Hashing.XxHash3` in the .NET app.
pub fn xxh3(data: &[u8]) -> u64 {
    xxh3_64(data)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn no_report(_: Progress) {}

    fn request(dir: &Path) -> ScanRequest {
        ScanRequest {
            roots: vec![Root {
                name: "Game".into(),
                path: dir.to_string_lossy().into_owned(),
            }],
            exclude: vec![],
            cache: vec![],
            threads: 2,
        }
    }

    fn write(dir: &Path, rel: &str, contents: &[u8]) {
        let path = dir.join(rel);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, contents).unwrap();
    }

    fn scan_ok(req: &ScanRequest) -> Manifest {
        scan(req, &AtomicBool::new(false), &no_report).unwrap()
    }

    #[test]
    fn the_case_of_a_path_makes_no_difference() {
        let file = |path: &str, hash: &str| FileEntry {
            root: "game".into(),
            path: path.into(),
            size: 3,
            hash: hash.into(),
        };
        let manifest = |files: Vec<FileEntry>| Manifest {
            format_version: FORMAT_VERSION,
            fingerprint: fingerprint_of(&files),
            file_count: files.len() as u64,
            total_size: 3 * files.len() as u64,
            skipped: Vec::new(),
            files,
        };

        let first = manifest(vec![
            file("r6/Scripts/b.reds", "0000000000000002"),
            file("r6/scripts/a.reds", "0000000000000001"),
        ]);
        let second = manifest(vec![
            file("r6/scripts/a.reds", "0000000000000001"),
            file("r6/scripts/B.reds", "0000000000000002"),
        ]);
        assert_eq!(first.fingerprint, second.fingerprint);
        let comparison = compare(&first, &second);
        assert!(comparison.same);
        assert!(comparison.missing.is_empty() && comparison.extra.is_empty());

        // A case-sensitive disk can hold both spellings: each is a file of its own
        let both = manifest(vec![
            file("r6/Scripts/a.reds", "0000000000000001"),
            file("r6/scripts/a.reds", "0000000000000001"),
        ]);
        assert_eq!(compare(&both, &second).missing.len(), 1);
        assert_ne!(both.fingerprint, second.fingerprint);
    }

    #[test]
    fn known_xxh3_values() {
        // Reference value of XXH3_64bits with seed 0. The .NET tests check more values against System.IO.Hashing.
        assert_eq!(xxh3(b""), 0x2d06800538d394c2);
    }

    #[test]
    fn manifest_lists_files_sorted_with_hashes() {
        let dir = tempfile::tempdir().unwrap();
        write(dir.path(), "bin/x64/game.exe", b"exe");
        write(dir.path(), "archive/pc/mod/a.archive", b"aaaa");
        write(dir.path(), "empty.txt", b"");

        let m = scan_ok(&request(dir.path()));
        let paths: Vec<_> = m.files.iter().map(|f| f.path.as_str()).collect();
        assert_eq!(
            paths,
            ["archive/pc/mod/a.archive", "bin/x64/game.exe", "empty.txt"]
        );
        assert_eq!(m.file_count, 3);
        assert_eq!(m.total_size, 7);
        assert_eq!(m.files[1].hash, hash_to_hex(xxh3(b"exe")));
        assert_eq!(m.files[2].hash, hash_to_hex(xxh3(b"")));
        assert!(m.skipped.is_empty());
    }

    #[test]
    fn large_files_hash_like_one_buffer() {
        let dir = tempfile::tempdir().unwrap();
        let data: Vec<u8> = (0..(READ_BUFFER_SIZE * 2 + 12345))
            .map(|i| (i * 31 % 251) as u8)
            .collect();
        write(dir.path(), "big.bin", &data);
        let m = scan_ok(&request(dir.path()));
        assert_eq!(m.files[0].hash, hash_to_hex(xxh3(&data)));
    }

    #[test]
    fn fingerprint_changes_with_contents_and_paths_only() {
        let a = tempfile::tempdir().unwrap();
        let b = tempfile::tempdir().unwrap();
        for dir in [a.path(), b.path()] {
            write(dir, "x/one.txt", b"1");
            write(dir, "two.txt", b"2");
        }
        let fa = scan_ok(&request(a.path()));
        assert_eq!(fa.fingerprint, scan_ok(&request(b.path())).fingerprint);

        write(b.path(), "two.txt", b"3");
        let changed = scan_ok(&request(b.path()));
        assert_ne!(fa.fingerprint, changed.fingerprint);

        let cmp = compare(&fa, &changed);
        assert!(!cmp.same);
        assert_eq!(cmp.changed.len(), 1);
        assert_eq!(cmp.changed[0].path, "two.txt");
        assert!(cmp.missing.is_empty() && cmp.extra.is_empty());

        fs::remove_file(b.path().join("two.txt")).unwrap();
        write(b.path(), "three.txt", b"3");
        let cmp = compare(&fa, &scan_ok(&request(b.path())));
        assert_eq!(
            cmp.missing
                .iter()
                .map(|f| f.path.as_str())
                .collect::<Vec<_>>(),
            ["two.txt"]
        );
        assert_eq!(
            cmp.extra
                .iter()
                .map(|f| f.path.as_str())
                .collect::<Vec<_>>(),
            ["three.txt"]
        );
    }

    #[test]
    fn excludes_match_root_relative_paths_case_insensitively() {
        let dir = tempfile::tempdir().unwrap();
        write(dir.path(), "r6/logs/redscript.log", b"log");
        write(
            dir.path(),
            "bin/x64/plugins/cyber_engine_tweaks/cyber_engine_tweaks.LOG",
            b"log",
        );
        write(dir.path(), "r6/scripts/mod.reds", b"code");
        let mut req = request(dir.path());
        req.exclude = vec!["Game/r6/logs/**".into(), "Game/**/*.log".into()];
        let m = scan_ok(&req);
        assert_eq!(
            m.files.iter().map(|f| f.path.as_str()).collect::<Vec<_>>(),
            ["r6/scripts/mod.reds"]
        );
    }

    #[test]
    fn cache_is_used_only_when_size_and_time_match() {
        let dir = tempfile::tempdir().unwrap();
        write(dir.path(), "a.txt", b"real");
        let modified = to_dotnet_ticks(
            fs::metadata(dir.path().join("a.txt"))
                .unwrap()
                .modified()
                .unwrap(),
        );

        let mut req = request(dir.path());
        req.cache = vec![CacheEntry {
            root: "Game".into(),
            path: "a.txt".into(),
            size: 4,
            modified,
            hash: hash_to_hex(42),
        }];
        assert_eq!(scan_ok(&req).files[0].hash, hash_to_hex(42));

        req.cache[0].modified += 1;
        assert_eq!(scan_ok(&req).files[0].hash, hash_to_hex(xxh3(b"real")));
    }

    #[test]
    fn cancelled_scan_stops() {
        let dir = tempfile::tempdir().unwrap();
        write(dir.path(), "a.txt", b"a");
        let result = scan(&request(dir.path()), &AtomicBool::new(true), &no_report);
        assert!(matches!(result, Err(ScanError::Cancelled)));
    }

    #[test]
    fn missing_root_is_an_error() {
        let req = ScanRequest {
            roots: vec![Root {
                name: "Game".into(),
                path: "/definitely/not/here".into(),
            }],
            exclude: vec![],
            cache: vec![],
            threads: 0,
        };
        assert!(matches!(
            scan(&req, &AtomicBool::new(false), &no_report),
            Err(ScanError::Invalid(_))
        ));
    }

    #[test]
    fn dotnet_ticks_match_known_value() {
        // 2001-09-09T01:46:40Z = Unix 1_000_000_000.
        let t = UNIX_EPOCH + std::time::Duration::new(1_000_000_000, 123_456_789);
        assert_eq!(to_dotnet_ticks(t), 631_355_968_001_234_567);
    }
}
