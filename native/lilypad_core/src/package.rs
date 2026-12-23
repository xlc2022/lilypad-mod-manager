//! The `.lpd` setup file: one zip archive holding a loadout's records and the files that can't be downloaded again.
//!
//! Layout (format version 2):
//! - `manifest.json`: the loadout's records, written by the .NET side and stored here as-is (deflate).
//! - `fingerprint.json` (optional): the same-setup fingerprint of the exporting machine's game folder (deflate).
//! - `blobs/<xxhash3 as 16 hex digits>`: file contents (zstd). Every blob is checked against its name when it is
//!   written and again when it is extracted, so a damaged setup file is reported instead of imported.

use std::collections::HashMap;
use std::fs::File;
use std::io::{BufReader, BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;

use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use xxhash_rust::xxh3::Xxh3;
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

use crate::fingerprint::{hash_to_hex, Progress, ScanError};

pub const MANIFEST_ENTRY: &str = "manifest.json";
pub const FINGERPRINT_ENTRY: &str = "fingerprint.json";
pub const BLOB_FOLDER: &str = "blobs/";

const COPY_BUFFER_SIZE: usize = 1 << 20;
const ZSTD_LEVEL: i64 = 3;

/// A file to store in the package.
#[derive(Debug, Deserialize)]
pub struct BlobSource {
    /// xxHash3 of the contents as 16 hex digits; the file is checked against it.
    pub hash: String,
    /// Full path of a file holding the contents.
    pub path: String,
}

/// What to write.
#[derive(Debug, Deserialize)]
pub struct WriteRequest {
    /// Where to write the package. It is written next to it first and moved into place when complete.
    pub output: String,
    /// `manifest.json`, as JSON text.
    pub manifest: String,
    /// `fingerprint.json`, as JSON text, if any.
    #[serde(default)]
    pub fingerprint: Option<String>,
    pub blobs: Vec<BlobSource>,
}

/// A file stored in the package.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct StoredBlob {
    pub hash: String,
    /// Uncompressed size.
    pub size: u64,
}

/// What was written.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WriteResult {
    pub blobs: Vec<StoredBlob>,
    /// Size of the package file.
    pub package_size: u64,
}

/// Which package to read.
#[derive(Debug, Deserialize)]
pub struct ReadRequest {
    pub path: String,
}

/// The contents of a package, without the blob data.
#[derive(Debug, Serialize)]
pub struct PackageContents {
    pub manifest: String,
    pub fingerprint: Option<String>,
    pub blobs: Vec<StoredBlob>,
}

/// Which blobs to extract, and where to.
#[derive(Debug, Deserialize)]
pub struct ExtractRequest {
    pub path: String,
    pub hashes: Vec<String>,
    /// Folder to write them to, each as a file named by its hash.
    pub destination: String,
}

/// What was extracted.
#[derive(Debug, Serialize)]
pub struct ExtractResult {
    pub extracted: u64,
}

fn blob_entry(hash: &str) -> String {
    format!("{BLOB_FOLDER}{hash}")
}

fn is_hash(text: &str) -> bool {
    text.len() == 16
        && text
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

/// Throttles progress reports to about ten a second.
struct Reporter<'a> {
    started: Instant,
    last_ms: AtomicU64,
    files_done: AtomicU64,
    files_total: u64,
    bytes_done: AtomicU64,
    bytes_total: u64,
    report: &'a (dyn Fn(Progress) + Sync),
}

impl<'a> Reporter<'a> {
    fn new(files_total: u64, bytes_total: u64, report: &'a (dyn Fn(Progress) + Sync)) -> Self {
        Reporter {
            started: Instant::now(),
            last_ms: AtomicU64::new(0),
            files_done: AtomicU64::new(0),
            files_total,
            bytes_done: AtomicU64::new(0),
            bytes_total,
            report,
        }
    }

    fn tick(&self, force: bool) {
        let now = self.started.elapsed().as_millis() as u64;
        let last = self.last_ms.load(Ordering::Relaxed);
        if force
            || (now >= last + 100
                && self
                    .last_ms
                    .compare_exchange(last, now, Ordering::Relaxed, Ordering::Relaxed)
                    .is_ok())
        {
            (self.report)(Progress {
                files_done: self.files_done.load(Ordering::Relaxed),
                files_total: self.files_total,
                bytes_done: self.bytes_done.load(Ordering::Relaxed),
                bytes_total: self.bytes_total,
            });
        }
    }
}

/// Copies `reader` to `writer`, hashing what passes through. Returns (hash, length).
fn copy_hashing(
    reader: &mut impl Read,
    writer: &mut impl Write,
    cancel: &AtomicBool,
    reporter: &Reporter,
) -> Result<(u64, u64), ScanError> {
    let mut hasher = Xxh3::new();
    let mut buffer = vec![0u8; COPY_BUFFER_SIZE];
    let mut total = 0u64;
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err(ScanError::Cancelled);
        }
        let read = match reader.read(&mut buffer) {
            Ok(0) => break,
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(invalid(e.to_string())),
        };
        hasher.update(&buffer[..read]);
        writer
            .write_all(&buffer[..read])
            .map_err(|e| invalid(e.to_string()))?;
        total += read as u64;
        reporter
            .bytes_done
            .fetch_add(read as u64, Ordering::Relaxed);
        reporter.tick(false);
    }
    Ok((hasher.digest(), total))
}

/// Writes a package. Blobs are checked against their hashes; a mismatch fails the whole write and leaves no file.
pub fn write(
    request: &WriteRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<WriteResult, ScanError> {
    serde_json::from_str::<serde_json::Value>(&request.manifest)
        .map_err(|e| invalid(format!("bad manifest: {e}")))?;
    if let Some(fingerprint) = &request.fingerprint {
        serde_json::from_str::<serde_json::Value>(fingerprint)
            .map_err(|e| invalid(format!("bad fingerprint: {e}")))?;
    }

    let mut blobs: Vec<&BlobSource> = Vec::with_capacity(request.blobs.len());
    let mut seen = std::collections::HashSet::new();
    let mut bytes_total = 0u64;
    for blob in &request.blobs {
        if !is_hash(&blob.hash) {
            return Err(invalid(format!("bad blob hash `{}`", blob.hash)));
        }
        if seen.insert(blob.hash.as_str()) {
            bytes_total += std::fs::metadata(&blob.path).map(|m| m.len()).unwrap_or(0);
            blobs.push(blob);
        }
    }
    blobs.sort_by(|a, b| a.hash.cmp(&b.hash));

    let output = PathBuf::from(&request.output);
    let mut temp_name = output.file_name().unwrap_or_default().to_os_string();
    temp_name.push(".tmp");
    let temp = output.with_file_name(temp_name);
    let result = write_to(&temp, request, &blobs, bytes_total, cancel, report);
    match result {
        Ok(stored) => {
            if let Err(e) = std::fs::rename(&temp, &output) {
                let _ = std::fs::remove_file(&temp);
                return Err(invalid(format!(
                    "couldn't move the package into place: {e}"
                )));
            }
            let package_size = std::fs::metadata(&output).map(|m| m.len()).unwrap_or(0);
            Ok(WriteResult {
                blobs: stored,
                package_size,
            })
        }
        Err(e) => {
            let _ = std::fs::remove_file(&temp);
            Err(e)
        }
    }
}

fn write_to(
    temp: &Path,
    request: &WriteRequest,
    blobs: &[&BlobSource],
    bytes_total: u64,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<Vec<StoredBlob>, ScanError> {
    let file = File::create(temp)
        .map_err(|e| invalid(format!("couldn't create {}: {e}", temp.display())))?;
    let mut zip = ZipWriter::new(BufWriter::new(file));
    let text = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated);
    let blob_options = SimpleFileOptions::default()
        .compression_method(CompressionMethod::Zstd)
        .compression_level(Some(ZSTD_LEVEL))
        .large_file(true);
    let zip_error = |e: zip::result::ZipError| invalid(e.to_string());
    let io_error = |e: std::io::Error| invalid(e.to_string());

    let reporter = Reporter::new(blobs.len() as u64, bytes_total, report);
    reporter.tick(true);

    let mut stored = Vec::with_capacity(blobs.len());
    for blob in blobs {
        zip.start_file(blob_entry(&blob.hash), blob_options)
            .map_err(zip_error)?;
        let mut source = BufReader::new(
            File::open(&blob.path)
                .map_err(|e| invalid(format!("couldn't read stored file {}: {e}", blob.hash)))?,
        );
        let (hash, size) = copy_hashing(&mut source, &mut zip, cancel, &reporter)?;
        if hash_to_hex(hash) != blob.hash {
            return Err(invalid(format!(
                "stored file {} doesn't match its hash (its contents hash to {})",
                blob.hash,
                hash_to_hex(hash)
            )));
        }
        stored.push(StoredBlob {
            hash: blob.hash.clone(),
            size,
        });
        reporter.files_done.fetch_add(1, Ordering::Relaxed);
    }

    if let Some(fingerprint) = &request.fingerprint {
        zip.start_file(FINGERPRINT_ENTRY, text).map_err(zip_error)?;
        zip.write_all(fingerprint.as_bytes()).map_err(io_error)?;
    }
    // The manifest goes last, so a package cut short is recognisably incomplete.
    zip.start_file(MANIFEST_ENTRY, text).map_err(zip_error)?;
    zip.write_all(request.manifest.as_bytes())
        .map_err(io_error)?;

    let mut writer = zip.finish().map_err(zip_error)?;
    writer.flush().map_err(io_error)?;
    writer
        .into_inner()
        .map_err(|e| invalid(e.to_string()))?
        .sync_all()
        .map_err(io_error)?;
    reporter.tick(true);
    Ok(stored)
}

fn open(path: &str) -> Result<ZipArchive<BufReader<File>>, ScanError> {
    let file = File::open(path).map_err(|e| invalid(format!("couldn't open {path}: {e}")))?;
    ZipArchive::new(BufReader::new(file))
        .map_err(|e| invalid(format!("{path} isn't a setup file: {e}")))
}

fn read_text(
    zip: &mut ZipArchive<BufReader<File>>,
    name: &str,
) -> Result<Option<String>, ScanError> {
    let mut entry = match zip.by_name(name) {
        Ok(entry) => entry,
        Err(zip::result::ZipError::FileNotFound) => return Ok(None),
        Err(e) => return Err(invalid(format!("the setup file is damaged: {e}"))),
    };
    let mut text = String::new();
    entry
        .read_to_string(&mut text)
        .map_err(|e| invalid(format!("the setup file is damaged: {name}: {e}")))?;
    Ok(Some(text))
}

/// Reads a package's manifest, fingerprint and list of stored files.
pub fn read(request: &ReadRequest) -> Result<PackageContents, ScanError> {
    let mut zip = open(&request.path)?;
    let manifest = read_text(&mut zip, MANIFEST_ENTRY)?
        .ok_or_else(|| invalid("this isn't a setup file: it has no manifest"))?;
    let fingerprint = read_text(&mut zip, FINGERPRINT_ENTRY)?;

    let mut blobs = Vec::new();
    for index in 0..zip.len() {
        let entry = zip
            .by_index_raw(index)
            .map_err(|e| invalid(format!("the setup file is damaged: {e}")))?;
        let name = entry
            .name()
            .map_err(|e| invalid(format!("the setup file is damaged: {e}")))?;
        if let Some(hash) = name.strip_prefix(BLOB_FOLDER) {
            if is_hash(hash) {
                blobs.push(StoredBlob {
                    hash: hash.to_string(),
                    size: entry.size(),
                });
            }
        }
    }
    blobs.sort_by(|a, b| a.hash.cmp(&b.hash));
    Ok(PackageContents {
        manifest,
        fingerprint,
        blobs,
    })
}

/// Extracts stored files into a folder, in parallel, checking each against its hash.
pub fn extract(
    request: &ExtractRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<ExtractResult, ScanError> {
    for hash in &request.hashes {
        if !is_hash(hash) {
            return Err(invalid(format!("bad blob hash `{hash}`")));
        }
    }
    let destination = PathBuf::from(&request.destination);
    std::fs::create_dir_all(&destination)
        .map_err(|e| invalid(format!("couldn't create {}: {e}", destination.display())))?;

    // Sizes for progress, and a missing-file check before any work.
    let sizes: HashMap<String, u64> = read(&ReadRequest {
        path: request.path.clone(),
    })?
    .blobs
    .into_iter()
    .map(|b| (b.hash, b.size))
    .collect();
    let mut bytes_total = 0u64;
    for hash in &request.hashes {
        match sizes.get(hash) {
            Some(size) => bytes_total += size,
            None => {
                return Err(invalid(format!(
                    "the setup file is damaged: stored file {hash} is missing"
                )))
            }
        }
    }

    let reporter = Reporter::new(request.hashes.len() as u64, bytes_total, report);
    reporter.tick(true);

    request
        .hashes
        .par_iter()
        .map_init(
            || open(&request.path),
            |zip, hash| -> Result<(), ScanError> {
                let zip = zip.as_mut().map_err(|e| invalid(e.to_string()))?;
                let mut entry = zip.by_name(&blob_entry(hash)).map_err(|e| {
                    invalid(format!(
                        "the setup file is damaged: stored file {hash}: {e}"
                    ))
                })?;
                let target = destination.join(hash);
                let mut output =
                    BufWriter::new(File::create(&target).map_err(|e| {
                        invalid(format!("couldn't write {}: {e}", target.display()))
                    })?);
                let (actual, _) = copy_hashing(&mut entry, &mut output, cancel, &reporter)
                    .map_err(|e| match e {
                        ScanError::Cancelled => ScanError::Cancelled,
                        ScanError::Invalid(message) => invalid(format!(
                            "the setup file is damaged: stored file {hash}: {message}"
                        )),
                    })?;
                output.flush().map_err(|e| invalid(e.to_string()))?;
                if hash_to_hex(actual) != *hash {
                    return Err(invalid(format!(
                        "the setup file is damaged: stored file {hash} has different contents"
                    )));
                }
                reporter.files_done.fetch_add(1, Ordering::Relaxed);
                reporter.tick(false);
                Ok(())
            },
        )
        .collect::<Result<Vec<()>, ScanError>>()?;

    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    reporter.tick(true);
    Ok(ExtractResult {
        extracted: request.hashes.len() as u64,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fingerprint::xxh3;
    use std::fs;

    fn no_report(_: Progress) {}

    fn not_cancelled() -> AtomicBool {
        AtomicBool::new(false)
    }

    struct Fixture {
        dir: tempfile::TempDir,
        blobs: Vec<(String, Vec<u8>)>,
    }

    impl Fixture {
        fn new() -> Self {
            let dir = tempfile::tempdir().unwrap();
            let mut blobs = Vec::new();
            for (i, len) in [0usize, 10, 70_000, 2_000_000].into_iter().enumerate() {
                let data: Vec<u8> = (0..len).map(|j| ((j * 7 + i) % 256) as u8).collect();
                let hash = hash_to_hex(xxh3(&data));
                fs::write(dir.path().join(format!("src-{hash}")), &data).unwrap();
                blobs.push((hash, data));
            }
            Fixture { dir, blobs }
        }

        fn package(&self) -> PathBuf {
            self.dir.path().join("setup.lpd")
        }

        fn write_request(&self) -> WriteRequest {
            WriteRequest {
                output: self.package().to_string_lossy().into_owned(),
                manifest: r#"{"formatVersion":2,"loadoutName":"Test"}"#.into(),
                fingerprint: Some(r#"{"fingerprint":"0123456789abcdef"}"#.into()),
                blobs: self
                    .blobs
                    .iter()
                    .map(|(hash, _)| BlobSource {
                        hash: hash.clone(),
                        path: self
                            .dir
                            .path()
                            .join(format!("src-{hash}"))
                            .to_string_lossy()
                            .into_owned(),
                    })
                    .collect(),
            }
        }
    }

    #[test]
    fn write_read_and_extract_round_trip() {
        let fx = Fixture::new();
        let written = write(&fx.write_request(), &not_cancelled(), &no_report).unwrap();
        assert_eq!(written.blobs.len(), fx.blobs.len());
        assert!(written.package_size > 0);
        assert!(!fx.package().with_file_name("setup.lpd.tmp").exists());

        let contents = read(&ReadRequest {
            path: fx.package().to_string_lossy().into_owned(),
        })
        .unwrap();
        assert_eq!(contents.manifest, fx.write_request().manifest);
        assert_eq!(contents.fingerprint, fx.write_request().fingerprint);
        let mut expected: Vec<_> = fx
            .blobs
            .iter()
            .map(|(h, d)| StoredBlob {
                hash: h.clone(),
                size: d.len() as u64,
            })
            .collect();
        expected.sort_by(|a, b| a.hash.cmp(&b.hash));
        assert_eq!(contents.blobs, expected);

        let out = fx.dir.path().join("out");
        let request = ExtractRequest {
            path: fx.package().to_string_lossy().into_owned(),
            hashes: fx.blobs.iter().map(|(h, _)| h.clone()).collect(),
            destination: out.to_string_lossy().into_owned(),
        };
        assert_eq!(
            extract(&request, &not_cancelled(), &no_report)
                .unwrap()
                .extracted,
            fx.blobs.len() as u64
        );
        for (hash, data) in &fx.blobs {
            assert_eq!(&fs::read(out.join(hash)).unwrap(), data);
        }
    }

    #[test]
    fn a_blob_that_does_not_match_its_hash_fails_the_write_and_leaves_nothing() {
        let fx = Fixture::new();
        let mut request = fx.write_request();
        fs::write(&request.blobs[1].path, b"tampered").unwrap();
        request.blobs.truncate(2);
        let error = write(&request, &not_cancelled(), &no_report).unwrap_err();
        assert!(
            error.to_string().contains("doesn't match its hash"),
            "{error}"
        );
        assert!(!fx.package().exists());
        assert!(!fx.package().with_file_name("setup.lpd.tmp").exists());
    }

    #[test]
    fn a_package_that_cannot_be_moved_into_place_leaves_nothing() {
        let fx = Fixture::new();
        // A folder with a file in it can't be replaced
        fs::create_dir(fx.package()).unwrap();
        fs::write(fx.package().join("file"), b"in the way").unwrap();
        let error = write(&fx.write_request(), &not_cancelled(), &no_report).unwrap_err();
        assert!(error.to_string().contains("into place"), "{error}");
        assert!(!fx.package().with_file_name("setup.lpd.tmp").exists());
    }

    #[test]
    fn extracting_a_missing_blob_reports_a_damaged_file() {
        let fx = Fixture::new();
        write(&fx.write_request(), &not_cancelled(), &no_report).unwrap();
        let request = ExtractRequest {
            path: fx.package().to_string_lossy().into_owned(),
            hashes: vec!["00000000deadbeef".into()],
            destination: fx.dir.path().join("out").to_string_lossy().into_owned(),
        };
        let error = extract(&request, &not_cancelled(), &no_report).unwrap_err();
        assert!(error.to_string().contains("is missing"), "{error}");
    }

    #[test]
    fn reading_something_that_is_not_a_package_fails_cleanly() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("nope.lpd");
        fs::write(&path, b"not a zip").unwrap();
        assert!(read(&ReadRequest {
            path: path.to_string_lossy().into_owned()
        })
        .is_err());
    }

    #[test]
    fn duplicate_blobs_are_stored_once() {
        let fx = Fixture::new();
        let mut request = fx.write_request();
        let first = BlobSource {
            hash: request.blobs[0].hash.clone(),
            path: request.blobs[0].path.clone(),
        };
        request.blobs.push(first);
        let written = write(&request, &not_cancelled(), &no_report).unwrap();
        assert_eq!(written.blobs.len(), fx.blobs.len());
    }
}
