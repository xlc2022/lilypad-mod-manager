//! Game folder indexing: the file reading behind the app's rescans of a game folder.
//!
//! The .NET side (`GameLocationsService`) keeps the database logic: which files changed since the last scan and
//! whether the file hash database already knows a file. This module does the disk work for it:
//! [`list`] walks the folders and reads sizes and modification times, and [`hash_files`] hashes many files at once,
//! either fully or with the app's "minimal hash" (start, middle and end of the file plus its length).

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;

use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use xxhash_rust::xxh3::Xxh3;

use crate::fingerprint::{
    hash_file, hash_to_hex, relative_path, to_dotnet_ticks, Progress, Root, ScanError, SkippedEntry,
};
use crate::folder_change::is_temporary;

/// Block size of the minimal hash. Must match `MinimalHash` in `src/NexusMods.Sdk/Hashes/MinimalHash.cs`.
const MINIMAL_BLOCK: u64 = 64 * 1024;
/// Files up to this size are hashed fully by the minimal hash.
const MINIMAL_FULL_LIMIT: u64 = MINIMAL_BLOCK * 2;

/// Folders to list.
#[derive(Debug, Deserialize)]
pub struct ListRequest {
    pub roots: Vec<Root>,
}

/// Every file in the listed folders.
#[derive(Debug, Serialize)]
pub struct Listing {
    pub files: Vec<ListedFile>,
    /// Entries that could not be read. Their files are left out of `files`. An empty path means the whole root.
    pub errors: Vec<SkippedEntry>,
    /// Names of the roots that don't exist (or aren't folders).
    pub missing: Vec<String>,
}

/// A file found by [`list`].
#[derive(Debug, Serialize)]
pub struct ListedFile {
    pub root: String,
    /// Relative to the root, with `/` separators.
    pub path: String,
    pub size: u64,
    /// Last write time in .NET UTC ticks.
    pub modified: i64,
}

/// How [`hash_files`] hashes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum HashMode {
    /// xxHash3-64 of the whole file.
    Full,
    /// xxHash3-64 of the first, middle and last 64 KiB and the length; the whole file when it is 128 KiB or less.
    Minimal,
    /// MD5 of the whole file (32 hex digits), to compare with store file lists (GOG).
    Md5,
}

/// Files to hash.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HashRequest {
    /// Full paths.
    pub paths: Vec<String>,
    pub mode: HashMode,
    /// Number of files hashed at once. 0 picks a default.
    #[serde(default)]
    pub threads: usize,
}

/// One result per requested path, in the same order.
#[derive(Debug, Serialize)]
pub struct HashResults {
    pub results: Vec<HashResult>,
}

/// The hash of one file (16 hex digits; 32 for MD5), or why it couldn't be read.
#[derive(Debug, Serialize)]
pub struct HashResult {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub hash: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

/// Lists every file under the roots with its size and modification time. Roots that don't exist are
/// skipped and named in [`Listing::missing`].
pub fn list(request: &ListRequest, cancel: &AtomicBool) -> Result<Listing, ScanError> {
    let mut files = Vec::new();
    let mut errors = Vec::new();
    let mut missing = Vec::new();
    for root in &request.roots {
        let root_path = Path::new(&root.path);
        if !root_path.is_dir() {
            missing.push(root.name.clone());
            continue;
        }
        for entry in walkdir::WalkDir::new(root_path).follow_links(true) {
            if cancel.load(Ordering::Relaxed) {
                return Err(ScanError::Cancelled);
            }
            let entry = match entry {
                Ok(entry) => entry,
                Err(e) => {
                    let path = e.path().map_or_else(String::new, |p| {
                        relative_path(root_path, p)
                            .unwrap_or_else(|_| p.to_string_lossy().into_owned())
                    });
                    errors.push(SkippedEntry {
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
            let path = match relative_path(root_path, entry.path()) {
                Ok(path) => path,
                Err(reason) => {
                    errors.push(SkippedEntry {
                        root: root.name.clone(),
                        path: entry.path().to_string_lossy().into_owned(),
                        reason,
                    });
                    continue;
                }
            };
            match entry.metadata() {
                Ok(metadata) => match metadata.modified() {
                    Ok(modified) => files.push(ListedFile {
                        root: root.name.clone(),
                        path,
                        size: metadata.len(),
                        modified: to_dotnet_ticks(modified),
                    }),
                    Err(e) => errors.push(SkippedEntry {
                        root: root.name.clone(),
                        path,
                        reason: e.to_string(),
                    }),
                },
                Err(e) => errors.push(SkippedEntry {
                    root: root.name.clone(),
                    path,
                    reason: e.to_string(),
                }),
            }
        }
    }
    Ok(Listing {
        files,
        errors,
        missing,
    })
}

fn read_block(file: &mut File, offset: u64, buffer: &mut [u8]) -> std::io::Result<()> {
    file.seek(SeekFrom::Start(offset))?;
    file.read_exact(buffer)
}

/// The app's minimal hash of a file. See [`HashMode::Minimal`].
pub fn minimal_hash(
    path: &Path,
    cancel: &AtomicBool,
    bytes_done: &AtomicU64,
) -> Result<u64, String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let length = file.metadata().map_err(|e| e.to_string())?.len();
    if length <= MINIMAL_FULL_LIMIT {
        drop(file);
        return hash_file(path, cancel, bytes_done);
    }

    let mut buffer = vec![0u8; MINIMAL_BLOCK as usize];
    let mut hasher = Xxh3::new();
    let middle = (length / 2).min(length - MINIMAL_BLOCK);
    for offset in [0, length - MINIMAL_BLOCK, middle] {
        read_block(&mut file, offset, &mut buffer).map_err(|e| e.to_string())?;
        hasher.update(&buffer);
        bytes_done.fetch_add(MINIMAL_BLOCK, Ordering::Relaxed);
    }
    hasher.update(&length.to_le_bytes());
    Ok(hasher.digest())
}

/// Hashes the requested files in parallel. A file that can't be read gets an error instead of a hash.
/// MD5 of a whole file, as 32 lowercase hex digits.
pub fn md5_file(
    path: &Path,
    cancel: &AtomicBool,
    bytes_done: &AtomicU64,
) -> Result<String, String> {
    use md5::{Digest, Md5};
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Md5::new();
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err("cancelled".to_string());
        }
        let read = file.read(&mut buffer).map_err(|e| e.to_string())?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
        bytes_done.fetch_add(read as u64, Ordering::Relaxed);
    }
    Ok(hasher
        .finalize()
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect())
}

pub fn hash_files(
    request: &HashRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<HashResults, ScanError> {
    let files_total = request.paths.len() as u64;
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
                bytes_total: 0,
            });
        }
    };

    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(request.threads)
        .build()
        .map_err(|e| ScanError::Invalid(format!("could not start worker threads: {e}")))?;

    let results: Vec<HashResult> = pool.install(|| {
        request
            .paths
            .par_iter()
            .map(|path| {
                let path = Path::new(path);
                let result = match request.mode {
                    HashMode::Full => hash_file(path, cancel, &bytes_done).map(hash_to_hex),
                    HashMode::Minimal => minimal_hash(path, cancel, &bytes_done).map(hash_to_hex),
                    HashMode::Md5 => md5_file(path, cancel, &bytes_done),
                };
                files_done.fetch_add(1, Ordering::Relaxed);
                maybe_report(false);
                match result {
                    Ok(hash) => HashResult {
                        hash: Some(hash),
                        error: None,
                    },
                    Err(error) => HashResult {
                        hash: None,
                        error: Some(error),
                    },
                }
            })
            .collect()
    });

    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    maybe_report(true);
    Ok(HashResults { results })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fingerprint::xxh3;
    use std::fs;

    fn no_report(_: Progress) {}

    fn data(len: usize) -> Vec<u8> {
        (0..len).map(|i| (i * 131 % 251) as u8).collect()
    }

    /// The minimal hash written out the slow way, straight from the C# definition.
    fn reference_minimal(bytes: &[u8]) -> u64 {
        let len = bytes.len() as u64;
        if len <= MINIMAL_FULL_LIMIT {
            return xxh3(bytes);
        }
        let block = MINIMAL_BLOCK as usize;
        let middle = (len / 2).min(len - MINIMAL_BLOCK) as usize;
        let mut joined = Vec::new();
        joined.extend_from_slice(&bytes[..block]);
        joined.extend_from_slice(&bytes[bytes.len() - block..]);
        joined.extend_from_slice(&bytes[middle..middle + block]);
        joined.extend_from_slice(&len.to_le_bytes());
        xxh3(&joined)
    }

    #[test]
    fn minimal_hash_matches_the_definition_at_every_boundary() {
        let dir = tempfile::tempdir().unwrap();
        let block = MINIMAL_BLOCK as usize;
        for len in [
            0,
            1,
            block,
            2 * block,
            2 * block + 1,
            3 * block - 7,
            5 * block + 3,
            1_000_003,
        ] {
            let bytes = data(len);
            let path = dir.path().join(format!("f{len}"));
            fs::write(&path, &bytes).unwrap();
            let got = minimal_hash(&path, &AtomicBool::new(false), &AtomicU64::new(0)).unwrap();
            assert_eq!(got, reference_minimal(&bytes), "length {len}");
        }
    }

    #[test]
    fn md5_of_known_content() {
        let dir = tempfile::tempdir().unwrap();
        let a = dir.path().join("a");
        fs::write(&a, b"The quick brown fox jumps over the lazy dog").unwrap();
        let never = AtomicBool::new(false);
        let request = HashRequest {
            paths: vec![
                a.to_string_lossy().into_owned(),
                dir.path().join("missing").to_string_lossy().into_owned(),
            ],
            mode: HashMode::Md5,
            threads: 0,
        };
        let results = hash_files(&request, &never, &|_| {}).unwrap().results;
        assert_eq!(
            results[0].hash.as_deref(),
            Some("9e107d9d372bb6826bd81d3542a419d6")
        );
        assert!(results[1].error.is_some());
    }

    #[test]
    fn hash_files_keeps_order_and_reports_errors() {
        let dir = tempfile::tempdir().unwrap();
        let a = dir.path().join("a");
        let b = dir.path().join("b");
        fs::write(&a, b"aaa").unwrap();
        fs::write(&b, b"bbb").unwrap();
        let request = HashRequest {
            paths: vec![
                b.to_string_lossy().into_owned(),
                dir.path().join("missing").to_string_lossy().into_owned(),
                a.to_string_lossy().into_owned(),
            ],
            mode: HashMode::Full,
            threads: 2,
        };
        let results = hash_files(&request, &AtomicBool::new(false), &no_report)
            .unwrap()
            .results;
        assert_eq!(
            results[0].hash.as_deref(),
            Some(hash_to_hex(xxh3(b"bbb")).as_str())
        );
        assert!(results[1].hash.is_none() && results[1].error.is_some());
        assert_eq!(
            results[2].hash.as_deref(),
            Some(hash_to_hex(xxh3(b"aaa")).as_str())
        );
    }

    #[test]
    fn list_finds_files_with_sizes_and_skips_missing_roots() {
        let dir = tempfile::tempdir().unwrap();
        fs::create_dir_all(dir.path().join("x/y")).unwrap();
        fs::write(dir.path().join("x/y/z.bin"), b"12345").unwrap();
        fs::write(dir.path().join("top.txt"), b"1").unwrap();
        let request = ListRequest {
            roots: vec![
                Root {
                    name: "Game".into(),
                    path: dir.path().to_string_lossy().into_owned(),
                },
                Root {
                    name: "Saves".into(),
                    path: dir.path().join("nope").to_string_lossy().into_owned(),
                },
            ],
        };
        let mut listing = list(&request, &AtomicBool::new(false)).unwrap();
        listing.files.sort_by(|a, b| a.path.cmp(&b.path));
        let found: Vec<_> = listing
            .files
            .iter()
            .map(|f| (f.path.as_str(), f.size))
            .collect();
        assert_eq!(found, [("top.txt", 1), ("x/y/z.bin", 5)]);
        assert!(listing.errors.is_empty());
        assert_eq!(listing.missing, ["Saves"]);
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn list_names_what_it_could_not_read() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("readable.txt"), b"1").unwrap();
        fs::create_dir(dir.path().join("mods")).unwrap();
        std::os::unix::fs::symlink("/nonexistent/drive", dir.path().join("mods/elsewhere"))
            .unwrap();
        let request = ListRequest {
            roots: vec![Root {
                name: "Game".into(),
                path: dir.path().to_string_lossy().into_owned(),
            }],
        };
        let listing = list(&request, &AtomicBool::new(false)).unwrap();
        assert_eq!(listing.files.len(), 1);
        assert_eq!(listing.errors.len(), 1);
        assert_eq!(listing.errors[0].path, "mods/elsewhere");
    }
}
