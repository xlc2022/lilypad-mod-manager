//! Reader for Nx archives, the format the app's file store keeps every mod file in
//! (<https://nexus-mods.github.io/NexusMods.Archives.Nx/Specification/Overview>).
//!
//! Layout, as written by `NexusMods.Archives.Nx` 0.6:
//! - 8-byte header: magic `NXUS`, then a little-endian `u32` packing (high bits first) version `u7`, chunk size
//!   `u5` (`512 << n` bytes), header page count `u16` (4096-byte pages) and feature flags `u4`.
//! - Table of contents right after it: a `u64` packing TOC version `u2`, string pool size `u24`, block count `u18`
//!   and file count `u20`; then the file entries (20 bytes in version 0, 24 in version 1); then one `u32` per
//!   block (compressed size `u29`, compression `u3`); then the zstd-compressed string pool of file names.
//! - Blocks follow the header pages, each starting on a 4096-byte boundary. A file larger than the chunk size is
//!   split over consecutive blocks ("chunks"); smaller files share "SOLID" blocks at an offset.
//!
//! Every file read is checked against the xxHash3 the archive stores for it.

use std::collections::HashMap;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Mutex;

use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use xxhash_rust::xxh3::Xxh3;

use crate::fingerprint::{to_dotnet_ticks, Progress, ScanError};

const MAGIC: &[u8; 4] = b"NXUS";
const PAGE: u64 = 4096;
/// The newest archive version this reader understands (`NativeFileHeader.CurrentArchiveVersion`).
const MAX_VERSION: u32 = 1;
const COPY: u8 = 0;
const ZSTD: u8 = 1;
const LZ4: u8 = 2;

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

/// A file stored in an archive.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NxEntry {
    /// xxHash3 of the file's contents.
    pub hash: u64,
    pub decompressed_size: u64,
    /// Where the file starts in its (SOLID) block, once decompressed. 0 for chunked files.
    pub decompressed_block_offset: u32,
    pub file_path_index: u32,
    pub first_block_index: u32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NxBlock {
    /// Start of the block in the archive.
    pub offset: u64,
    pub compressed_size: u32,
    /// 0 copy, 1 zstd, 2 LZ4.
    pub compression: u8,
}

/// An archive's header and table of contents.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NxHeader {
    pub version: u32,
    pub chunk_size: u64,
    pub header_size: u64,
    pub entries: Vec<NxEntry>,
    pub blocks: Vec<NxBlock>,
    pub paths: Vec<String>,
}

impl NxHeader {
    fn chunk_count(&self, entry: &NxEntry) -> u64 {
        entry.decompressed_size.div_ceil(self.chunk_size)
    }

    /// The decompressed size of every block, from all the entries that use it. LZ4 blocks can only be
    /// decompressed whole, so this is what their buffers need.
    fn block_sizes(&self) -> Vec<usize> {
        let mut sizes = vec![0usize; self.blocks.len()];
        for entry in &self.entries {
            let chunks = self.chunk_count(entry);
            if chunks <= 1 {
                if let Some(size) = sizes.get_mut(entry.first_block_index as usize) {
                    *size = (*size).max(
                        entry.decompressed_block_offset as usize + entry.decompressed_size as usize,
                    );
                }
            } else {
                let mut remaining = entry.decompressed_size;
                for chunk in 0..chunks {
                    let length = remaining.min(self.chunk_size);
                    if let Some(size) =
                        sizes.get_mut(entry.first_block_index as usize + chunk as usize)
                    {
                        *size = (*size).max(length as usize);
                    }
                    remaining -= length;
                }
            }
        }
        sizes
    }
}

/// Reads and checks an archive's header and table of contents.
pub fn read_header(file: &mut File, path: &Path) -> Result<NxHeader, ScanError> {
    let damaged = |what: &str| {
        invalid(format!(
            "{} isn't a valid Nx archive: {what}",
            path.display()
        ))
    };

    let mut fixed = [0u8; 8];
    file.read_exact(&mut fixed)
        .map_err(|_| damaged("it is too short"))?;
    if &fixed[..4] != MAGIC {
        return Err(damaged("wrong magic"));
    }
    let packed = u32::from_le_bytes(fixed[4..8].try_into().unwrap());
    let version = packed >> 25;
    let chunk_bits = (packed >> 20) & 0x1F;
    let pages = (packed >> 4) & 0xFFFF;
    let flags = packed & 0xF;
    if version > MAX_VERSION {
        return Err(damaged(&format!(
            "version {version} is newer than this app understands"
        )));
    }
    if flags != 0 {
        return Err(damaged("it uses features this app doesn't understand"));
    }
    let chunk_size = 512u64 << chunk_bits;
    let header_size = pages as u64 * PAGE;
    if header_size < 16 {
        return Err(damaged("its header is empty"));
    }

    let mut header = vec![0u8; header_size as usize];
    header[..8].copy_from_slice(&fixed);
    file.read_exact(&mut header[8..])
        .map_err(|_| damaged("its header is cut short"))?;

    let mut position = 8usize;
    let toc = read_u64(&header, &mut position).ok_or_else(|| damaged("no table of contents"))?;
    let toc_version = (toc >> 62) as u32;
    let pool_size = ((toc >> 38) & 0xFF_FFFF) as usize;
    let block_count = ((toc >> 20) & 0x3_FFFF) as usize;
    let file_count = (toc & 0xF_FFFF) as usize;
    if toc_version > 1 {
        return Err(damaged(&format!(
            "table of contents version {toc_version} isn't supported"
        )));
    }

    let mut entries = Vec::with_capacity(file_count);
    for _ in 0..file_count {
        let hash = read_u64(&header, &mut position).ok_or_else(|| damaged("entries cut short"))?;
        let decompressed_size = if toc_version == 0 {
            read_u32(&header, &mut position).map(u64::from)
        } else {
            read_u64(&header, &mut position)
        }
        .ok_or_else(|| damaged("entries cut short"))?;
        let packed =
            read_u64(&header, &mut position).ok_or_else(|| damaged("entries cut short"))?;
        entries.push(NxEntry {
            hash,
            decompressed_size,
            decompressed_block_offset: (packed >> 38) as u32,
            file_path_index: ((packed >> 18) & 0xF_FFFF) as u32,
            first_block_index: (packed & 0x3_FFFF) as u32,
        });
    }

    let mut blocks = Vec::with_capacity(block_count);
    let mut offset = header_size;
    for _ in 0..block_count {
        let packed = read_u32(&header, &mut position).ok_or_else(|| damaged("blocks cut short"))?;
        let compressed_size = packed >> 3;
        blocks.push(NxBlock {
            offset,
            compressed_size,
            compression: (packed & 7) as u8,
        });
        offset = (offset + compressed_size as u64).div_ceil(PAGE) * PAGE;
    }

    let pool = header
        .get(position..position + pool_size)
        .ok_or_else(|| damaged("file names cut short"))?;
    let paths = if pool_size == 0 {
        Vec::new()
    } else {
        let names =
            zstd::stream::decode_all(pool).map_err(|_| damaged("file names are damaged"))?;
        names
            .split(|b| *b == 0)
            .filter(|s| !s.is_empty())
            .map(|s| String::from_utf8_lossy(s).into_owned())
            .collect()
    };

    let result = NxHeader {
        version,
        chunk_size,
        header_size,
        entries,
        blocks,
        paths,
    };
    for entry in &result.entries {
        let last = entry.first_block_index as u64 + result.chunk_count(entry).max(1);
        if last > result.blocks.len() as u64 && entry.decompressed_size > 0 {
            return Err(damaged("a file points past the last block"));
        }
    }
    Ok(result)
}

fn read_u32(bytes: &[u8], position: &mut usize) -> Option<u32> {
    let value = u32::from_le_bytes(bytes.get(*position..*position + 4)?.try_into().ok()?);
    *position += 4;
    Some(value)
}

fn read_u64(bytes: &[u8], position: &mut usize) -> Option<u64> {
    let value = u64::from_le_bytes(bytes.get(*position..*position + 8)?.try_into().ok()?);
    *position += 8;
    Some(value)
}

// ---------------------------------------------------------------------------------------------------------------
// Index: what the file store needs to know about every archive
// ---------------------------------------------------------------------------------------------------------------

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IndexRequest {
    pub archives: Vec<String>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct IndexedArchive {
    pub path: String,
    pub size: u64,
    /// Last write time, .NET ticks (UTC).
    pub modified: i64,
    pub entries: Vec<NxEntry>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct IndexFailure {
    pub path: String,
    pub error: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct IndexResult {
    pub archives: Vec<IndexedArchive>,
    pub errors: Vec<IndexFailure>,
}

/// Reads the table of contents of many archives in parallel. An unreadable archive is reported, not fatal.
pub fn index(request: &IndexRequest, cancel: &AtomicBool) -> Result<IndexResult, ScanError> {
    let results: Vec<Result<IndexedArchive, IndexFailure>> = request
        .archives
        .par_iter()
        .map(|path| {
            let fail = |error: String| IndexFailure {
                path: path.clone(),
                error,
            };
            if cancel.load(Ordering::Relaxed) {
                return Err(fail("cancelled".into()));
            }
            let mut file = File::open(path).map_err(|e| fail(e.to_string()))?;
            let metadata = file.metadata().map_err(|e| fail(e.to_string()))?;
            let header =
                read_header(&mut file, Path::new(path)).map_err(|e| fail(e.to_string()))?;
            Ok(IndexedArchive {
                path: path.clone(),
                size: metadata.len(),
                modified: metadata.modified().map(to_dotnet_ticks).unwrap_or(0),
                entries: header.entries,
            })
        })
        .collect();
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }

    let mut archives = Vec::new();
    let mut errors = Vec::new();
    for result in results {
        match result {
            Ok(archive) => archives.push(archive),
            Err(error) => errors.push(error),
        }
    }
    Ok(IndexResult { archives, errors })
}

// ---------------------------------------------------------------------------------------------------------------
// Extraction
// ---------------------------------------------------------------------------------------------------------------

/// Receives each decompressed piece of a requested file.
type Sink<'a> = &'a (dyn Fn(&Piece, &[u8]) -> Result<(), String> + Sync);

/// A piece of a file found in one block.
struct Piece {
    output: usize,
    /// Offset in the decompressed block.
    source: usize,
    length: usize,
    /// Offset in the file.
    target: u64,
}

/// Works out which blocks hold the requested files, and how many bytes of each block to decompress.
fn plan(
    header: &NxHeader,
    entries: &[NxEntry],
) -> Result<Vec<(usize, usize, Vec<Piece>)>, ScanError> {
    let mut by_block: HashMap<usize, (usize, Vec<Piece>)> = HashMap::new();
    for (output, entry) in entries.iter().enumerate() {
        let chunks = header.chunk_count(entry);
        if chunks <= 1 {
            if entry.decompressed_size == 0 {
                continue;
            }
            let start = entry.decompressed_block_offset as usize;
            let length = entry.decompressed_size as usize;
            let slot = by_block
                .entry(entry.first_block_index as usize)
                .or_insert_with(|| (0, Vec::new()));
            slot.0 = slot.0.max(start + length);
            slot.1.push(Piece {
                output,
                source: start,
                length,
                target: 0,
            });
        } else {
            let mut remaining = entry.decompressed_size;
            for chunk in 0..chunks {
                let length = remaining.min(header.chunk_size) as usize;
                let slot = by_block
                    .entry(entry.first_block_index as usize + chunk as usize)
                    .or_insert_with(|| (0, Vec::new()));
                slot.0 = slot.0.max(length);
                slot.1.push(Piece {
                    output,
                    source: 0,
                    length,
                    target: chunk * header.chunk_size,
                });
                remaining -= length as u64;
            }
        }
    }
    let mut plan: Vec<(usize, usize, Vec<Piece>)> = by_block
        .into_iter()
        .map(|(block, (size, pieces))| (block, size, pieces))
        .collect();
    plan.sort_by_key(|(block, _, _)| *block);
    for (block, size, _) in &plan {
        if *block >= header.blocks.len() {
            return Err(invalid("a file points past the last block"));
        }
        if *size as u64 > header.chunk_size.max(64 << 20) {
            return Err(invalid("a block is larger than the archive allows"));
        }
    }
    Ok(plan)
}

/// Reads and decompresses the first `size` bytes of a block whose whole decompressed size is `full_size`.
fn decompress_block(
    file: &mut File,
    block: &NxBlock,
    size: usize,
    full_size: usize,
) -> Result<Vec<u8>, String> {
    let mut compressed = vec![0u8; block.compressed_size as usize];
    file.seek(SeekFrom::Start(block.offset))
        .and_then(|_| file.read_exact(&mut compressed))
        .map_err(|e| format!("couldn't read a block: {e}"))?;
    match block.compression {
        COPY => {
            if compressed.len() < size {
                return Err("a stored block is too short".into());
            }
            compressed.truncate(size);
            Ok(compressed)
        }
        ZSTD => {
            let mut output = vec![0u8; size];
            let mut decoder = zstd::stream::read::Decoder::with_buffer(&compressed[..])
                .map_err(|e| format!("a block is damaged: {e}"))?;
            decoder
                .read_exact(&mut output)
                .map_err(|e| format!("a block is damaged: {e}"))?;
            Ok(output)
        }
        LZ4 => {
            let mut output = vec![0u8; full_size.max(size)];
            let written = lz4_flex::block::decompress_into(&compressed, &mut output)
                .map_err(|e| format!("a block is damaged: {e}"))?;
            if written < size {
                return Err("a block is damaged: it is too short".into());
            }
            output.truncate(size);
            Ok(output)
        }
        other => Err(format!("a block uses unknown compression {other}")),
    }
}

/// Decompresses every block the plan needs, in parallel, and hands each piece to `sink`.
fn run(
    path: &Path,
    header: &NxHeader,
    plan: &[(usize, usize, Vec<Piece>)],
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
    files_total: u64,
    sink: Sink<'_>,
) -> Result<(), ScanError> {
    let bytes_total: u64 = plan.iter().map(|(_, size, _)| *size as u64).sum();
    let bytes_done = AtomicU64::new(0);
    let full_sizes = header.block_sizes();
    report(Progress {
        files_done: 0,
        files_total,
        bytes_done: 0,
        bytes_total,
    });

    plan.par_iter()
        .map_init(
            || File::open(path),
            |file, (block, size, pieces)| -> Result<(), ScanError> {
                if cancel.load(Ordering::Relaxed) {
                    return Err(ScanError::Cancelled);
                }
                let file = file
                    .as_mut()
                    .map_err(|e| invalid(format!("couldn't open {}: {e}", path.display())))?;
                let data =
                    decompress_block(file, &header.blocks[*block], *size, full_sizes[*block])
                        .map_err(|e| invalid(format!("{}: {e}", path.display())))?;
                for piece in pieces {
                    let bytes = data
                        .get(piece.source..piece.source + piece.length)
                        .ok_or_else(|| {
                            invalid(format!("{}: a file is outside its block", path.display()))
                        })?;
                    sink(piece, bytes).map_err(invalid)?;
                }
                let done = bytes_done.fetch_add(*size as u64, Ordering::Relaxed) + *size as u64;
                report(Progress {
                    files_done: 0,
                    files_total,
                    bytes_done: done,
                    bytes_total,
                });
                Ok(())
            },
        )
        .collect::<Result<Vec<()>, ScanError>>()?;
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    Ok(())
}

fn find_entries(header: &NxHeader, hashes: &[u64], path: &Path) -> Result<Vec<NxEntry>, ScanError> {
    let by_hash: HashMap<u64, &NxEntry> = header.entries.iter().map(|e| (e.hash, e)).collect();
    hashes
        .iter()
        .map(|hash| {
            by_hash.get(hash).map(|e| **e).ok_or_else(|| {
                invalid(format!(
                    "{} doesn't contain file {hash:016x}",
                    path.display()
                ))
            })
        })
        .collect()
}

fn hash_mismatch(path: &Path, expected: u64, actual: u64) -> ScanError {
    invalid(format!(
        "{} is damaged: file {expected:016x} came out as {actual:016x}",
        path.display()
    ))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExtractTarget {
    /// xxHash3 as 16 hex digits.
    pub hash: String,
    pub destination: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExtractRequest {
    pub archive: String,
    pub files: Vec<ExtractTarget>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExtractResult {
    pub extracted: u64,
    pub bytes: u64,
}

fn parse_hash(hex: &str) -> Result<u64, ScanError> {
    u64::from_str_radix(hex, 16).map_err(|_| invalid(format!("bad hash `{hex}`")))
}

/// Extracts files from one archive to disk. Each destination's folder must exist. Every file is checked against
/// its hash; on any failure the files written so far are left for the caller to clean up.
pub fn extract(
    request: &ExtractRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<ExtractResult, ScanError> {
    let path = PathBuf::from(&request.archive);
    let mut file =
        File::open(&path).map_err(|e| invalid(format!("couldn't open {}: {e}", path.display())))?;
    let header = read_header(&mut file, &path)?;
    drop(file);

    let hashes = request
        .files
        .iter()
        .map(|f| parse_hash(&f.hash))
        .collect::<Result<Vec<_>, _>>()?;
    let entries = find_entries(&header, &hashes, &path)?;
    let plan = plan(&header, &entries)?;

    // Create every output at its final size first, so chunks can be written in any order.
    let outputs = request
        .files
        .iter()
        .zip(&entries)
        .map(|(target, entry)| {
            let output = File::create(&target.destination).and_then(|f| {
                f.set_len(entry.decompressed_size)?;
                Ok(f)
            });
            output
                .map(Mutex::new)
                .map_err(|e| invalid(format!("couldn't write {}: {e}", target.destination)))
        })
        .collect::<Result<Vec<_>, _>>()?;

    run(
        &path,
        &header,
        &plan,
        cancel,
        report,
        entries.len() as u64,
        &|piece, bytes| {
            let mut output = outputs[piece.output].lock().unwrap();
            output
                .seek(SeekFrom::Start(piece.target))
                .and_then(|_| output.write_all(bytes))
                .map_err(|e| {
                    format!(
                        "couldn't write {}: {e}",
                        request.files[piece.output].destination
                    )
                })
        },
    )?;
    drop(outputs);

    // Check every written file against the hash the archive stores for it.
    request
        .files
        .par_iter()
        .zip(entries.par_iter())
        .try_for_each(|(target, entry)| -> Result<(), ScanError> {
            let actual = hash_file(Path::new(&target.destination))
                .map_err(|e| invalid(format!("couldn't read {}: {e}", target.destination)))?;
            if actual != entry.hash {
                return Err(hash_mismatch(&path, entry.hash, actual));
            }
            Ok(())
        })?;

    Ok(ExtractResult {
        extracted: entries.len() as u64,
        bytes: entries.iter().map(|e| e.decompressed_size).sum(),
    })
}

fn hash_file(path: &Path) -> std::io::Result<u64> {
    let mut file = File::open(path)?;
    let mut hasher = Xxh3::new();
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.digest())
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReadRequest {
    pub archive: String,
    /// xxHash3s as 16 hex digits.
    pub hashes: Vec<String>,
}

/// Reads files from one archive into memory, checked against their hashes. Returns the files' contents one after
/// the other, in the order asked; the caller knows each size from the index.
pub fn read(request: &ReadRequest, cancel: &AtomicBool) -> Result<Vec<u8>, ScanError> {
    let path = PathBuf::from(&request.archive);
    let mut file =
        File::open(&path).map_err(|e| invalid(format!("couldn't open {}: {e}", path.display())))?;
    let header = read_header(&mut file, &path)?;
    drop(file);

    let hashes = request
        .hashes
        .iter()
        .map(|h| parse_hash(h))
        .collect::<Result<Vec<_>, _>>()?;
    let entries = find_entries(&header, &hashes, &path)?;
    let plan = plan(&header, &entries)?;

    let mut starts = Vec::with_capacity(entries.len());
    let mut total = 0u64;
    for entry in &entries {
        starts.push(total as usize);
        total += entry.decompressed_size;
    }
    if total > isize::MAX as u64 {
        return Err(invalid("too much to read at once"));
    }
    let output = Mutex::new(vec![0u8; total as usize]);
    let no_report = |_: Progress| {};
    run(
        &path,
        &header,
        &plan,
        cancel,
        &no_report,
        entries.len() as u64,
        &|piece, bytes| {
            let start = starts[piece.output] + piece.target as usize;
            output.lock().unwrap()[start..start + bytes.len()].copy_from_slice(bytes);
            Ok(())
        },
    )?;
    let output = output.into_inner().unwrap();

    for (entry, start) in entries.iter().zip(&starts) {
        let actual =
            xxhash_rust::xxh3::xxh3_64(&output[*start..*start + entry.decompressed_size as usize]);
        if actual != entry.hash {
            return Err(hash_mismatch(&path, entry.hash, actual));
        }
    }
    Ok(output)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Archives written by `NexusMods.Archives.Nx` 0.6.4 (see `tests/fixtures/nx/README.md`): two solid blocks' worth
    /// of small files and two chunked files, with zstd or LZ4.
    fn fixture(name: &str) -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("tests/fixtures/nx")
            .join(name)
    }

    fn text(length: usize) -> Vec<u8> {
        (0..length).map(|i| b'a' + (i * 7 % 13) as u8).collect()
    }

    fn no_report(_: Progress) {}

    #[test]
    fn reads_the_header_like_the_dotnet_library() {
        for name in ["zstd.nx", "lz4.nx"] {
            let path = fixture(name);
            let header = read_header(&mut File::open(&path).unwrap(), &path).unwrap();
            assert_eq!(header.version, 1);
            assert_eq!(header.chunk_size, 16384);
            assert_eq!(header.header_size, 4096);
            assert_eq!(
                header.paths,
                vec![
                    "a.txt",
                    "chunked-noise.bin",
                    "chunked-text.txt",
                    "dir/b.txt",
                    "noise.bin"
                ]
            );
            let offsets: Vec<u64> = header.blocks.iter().map(|b| b.offset).collect();
            assert_eq!(
                offsets,
                vec![4096, 8192, 12288, 16384, 20480, 36864, 53248, 61440]
            );
            let solid = if name == "zstd.nx" { ZSTD } else { LZ4 };
            let compressions: Vec<u8> = header.blocks.iter().map(|b| b.compression).collect();
            assert_eq!(
                compressions,
                vec![solid, solid, solid, solid, COPY, COPY, COPY, solid]
            );
            assert_eq!(
                header.entries,
                vec![
                    NxEntry {
                        hash: 0x98c88b3f769ac2e5,
                        decompressed_size: 50001,
                        decompressed_block_offset: 0,
                        file_path_index: 2,
                        first_block_index: 0
                    },
                    NxEntry {
                        hash: 0x2d7df61349f60527,
                        decompressed_size: 40000,
                        decompressed_block_offset: 0,
                        file_path_index: 1,
                        first_block_index: 4
                    },
                    NxEntry {
                        hash: 0x059af33e8da1c8d0,
                        decompressed_size: 100,
                        decompressed_block_offset: 0,
                        file_path_index: 0,
                        first_block_index: 7
                    },
                    NxEntry {
                        hash: 0x549a7b1fc8753868,
                        decompressed_size: 3000,
                        decompressed_block_offset: 100,
                        file_path_index: 3,
                        first_block_index: 7
                    },
                    NxEntry {
                        hash: 0xe24faeaeccaab96f,
                        decompressed_size: 700,
                        decompressed_block_offset: 3100,
                        file_path_index: 4,
                        first_block_index: 7
                    },
                ]
            );
        }
    }

    #[test]
    fn extracts_every_kind_of_block_to_disk_and_memory() {
        for name in ["zstd.nx", "lz4.nx"] {
            let path = fixture(name);
            let dir = tempfile::tempdir().unwrap();
            let all = [
                "98c88b3f769ac2e5",
                "2d7df61349f60527",
                "059af33e8da1c8d0",
                "549a7b1fc8753868",
                "e24faeaeccaab96f",
            ];
            let request = ExtractRequest {
                archive: path.to_string_lossy().into_owned(),
                files: all
                    .iter()
                    .map(|h| ExtractTarget {
                        hash: h.to_string(),
                        destination: dir.path().join(h).to_string_lossy().into_owned(),
                    })
                    .collect(),
            };
            let result = extract(&request, &AtomicBool::new(false), &no_report).unwrap();
            assert_eq!(result.extracted, 5);
            assert_eq!(
                std::fs::read(dir.path().join(all[0])).unwrap(),
                text(50_001)
            );
            assert_eq!(std::fs::read(dir.path().join(all[2])).unwrap(), text(100));
            assert_eq!(std::fs::read(dir.path().join(all[3])).unwrap(), text(3000));
            assert_eq!(
                std::fs::metadata(dir.path().join(all[1])).unwrap().len(),
                40_000
            );

            let bytes = read(
                &ReadRequest {
                    archive: path.to_string_lossy().into_owned(),
                    hashes: vec![all[3].into(), all[0].into()],
                },
                &AtomicBool::new(false),
            )
            .unwrap();
            assert_eq!(bytes.len(), 3000 + 50_001);
            assert_eq!(&bytes[..3000], &text(3000)[..]);
            assert_eq!(&bytes[3000..], &text(50_001)[..]);
        }
    }

    #[test]
    fn reports_damage_instead_of_returning_bad_data() {
        let dir = tempfile::tempdir().unwrap();
        let copy = dir.path().join("damaged.nx");
        let mut bytes = std::fs::read(fixture("zstd.nx")).unwrap();
        // Flip a byte inside the stored (uncompressed) chunk of the 40000-byte file.
        bytes[20480 + 100] ^= 0xFF;
        std::fs::write(&copy, &bytes).unwrap();

        let error = read(
            &ReadRequest {
                archive: copy.to_string_lossy().into_owned(),
                hashes: vec!["2d7df61349f60527".into()],
            },
            &AtomicBool::new(false),
        )
        .unwrap_err();
        assert!(error.to_string().contains("damaged"), "{error}");

        let missing = read(
            &ReadRequest {
                archive: copy.to_string_lossy().into_owned(),
                hashes: vec!["0000000000000001".into()],
            },
            &AtomicBool::new(false),
        )
        .unwrap_err();
        assert!(missing.to_string().contains("doesn't contain"), "{missing}");

        std::fs::write(&copy, b"NXUS").unwrap();
        assert!(read_header(&mut File::open(&copy).unwrap(), &copy).is_err());
        std::fs::write(&copy, b"not an archive at all").unwrap();
        assert!(read_header(&mut File::open(&copy).unwrap(), &copy).is_err());
    }

    #[test]
    fn indexes_many_archives_and_reports_bad_ones() {
        let dir = tempfile::tempdir().unwrap();
        let bad = dir.path().join("bad.nx");
        std::fs::write(&bad, b"nope").unwrap();
        let result = index(
            &IndexRequest {
                archives: vec![
                    fixture("zstd.nx").to_string_lossy().into_owned(),
                    bad.to_string_lossy().into_owned(),
                    fixture("lz4.nx").to_string_lossy().into_owned(),
                ],
            },
            &AtomicBool::new(false),
        )
        .unwrap();
        assert_eq!(result.archives.len(), 2);
        assert_eq!(result.archives[0].entries.len(), 5);
        assert_eq!(result.archives[0].size, 65536);
        assert_eq!(result.errors.len(), 1);
        assert_eq!(result.errors[0].path, bad.to_string_lossy());
    }
}
