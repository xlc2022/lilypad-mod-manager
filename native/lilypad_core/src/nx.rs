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
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::Mutex;

use rayon::prelude::*;
use xxhash_rust::xxh3::Xxh3;

use crate::fingerprint::ScanError;

const MAGIC: &[u8; 4] = b"NXUS";
const PAGE: u64 = 4096;
/// The newest archive version this reader understands (`NativeFileHeader.CurrentArchiveVersion`).
const MAX_VERSION: u32 = 1;
pub const COPY: u8 = 0;
pub const ZSTD: u8 = 1;
pub const LZ4: u8 = 2;

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

/// A file stored in an archive.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NxEntry {
    /// xxHash3 of the file's contents.
    pub hash: u64,
    pub decompressed_size: u64,
    /// Where the file starts in its (SOLID) block, once decompressed. 0 for chunked files.
    pub decompressed_block_offset: u32,
    pub file_path_index: u32,
    pub first_block_index: u32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NxBlock {
    /// Start of the block in the archive.
    pub offset: u64,
    pub compressed_size: u32,
    /// 0 copy, 1 zstd, 2 LZ4.
    pub compression: u8,
}

/// An archive's header and table of contents.
#[derive(Debug, Clone)]
pub struct NxHeader {
    pub version: u32,
    pub chunk_size: u64,
    pub header_size: u64,
    pub entries: Vec<NxEntry>,
    pub blocks: Vec<NxBlock>,
    pub paths: Vec<String>,
}

impl NxHeader {
    pub fn chunk_count(&self, entry: &NxEntry) -> u64 {
        entry.decompressed_size.div_ceil(self.chunk_size)
    }

    /// The decompressed size of every block, from all the entries that use it. LZ4 blocks can only be
    /// decompressed whole, so this is what their buffers need.
    pub fn block_sizes(&self) -> Vec<usize> {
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
// Reading files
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

/// Reads a block as it is stored.
pub fn read_block(file: &mut File, block: &NxBlock) -> Result<Vec<u8>, String> {
    let mut stored = vec![0u8; block.compressed_size as usize];
    file.seek(SeekFrom::Start(block.offset))
        .and_then(|_| file.read_exact(&mut stored))
        .map_err(|e| format!("couldn't read a block: {e}"))?;
    Ok(stored)
}

/// Reads and decompresses the first `size` bytes of a block whose whole decompressed size is `full_size`.
pub fn decompress_block(
    file: &mut File,
    block: &NxBlock,
    size: usize,
    full_size: usize,
) -> Result<Vec<u8>, String> {
    let mut compressed = read_block(file, block)?;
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
    sink: Sink<'_>,
) -> Result<(), ScanError> {
    let full_sizes = header.block_sizes();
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
                Ok(())
            },
        )
        .collect::<Result<Vec<()>, ScanError>>()?;
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    Ok(())
}

fn hash_mismatch(path: &Path, expected: u64, actual: u64) -> ScanError {
    invalid(format!(
        "{} is damaged: file {expected:016x} came out as {actual:016x}",
        path.display()
    ))
}

/// Where a file being extracted is written to.
enum Output {
    /// Its contents arrive in one piece, so it is created when they do. This keeps an archive with thousands of small
    /// files from having them all open at once.
    Whole(AtomicBool),
    /// Created at its final size up front, so that its chunks can be written in any order.
    Chunked(Mutex<File>),
}

/// Extracts files from the archive at `path` to disk. Each destination's folder must exist. Every file is checked
/// against its hash. When anything fails, every file this call wrote is removed again, so that a cut-off or damaged
/// file is never left behind. `on_file` is called, from any thread, as each file is written.
pub fn extract(
    path: &Path,
    header: &NxHeader,
    files: &[(NxEntry, PathBuf)],
    cancel: &AtomicBool,
    on_file: &(dyn Fn() + Sync),
) -> Result<(), ScanError> {
    let entries: Vec<NxEntry> = files.iter().map(|(entry, _)| *entry).collect();
    let plan = plan(header, &entries)?;
    let cant_write =
        |to: &Path, e: std::io::Error| invalid(format!("couldn't write {}: {e}", to.display()));

    let mut outputs = Vec::with_capacity(files.len());
    let mut result = Ok(());
    for (entry, destination) in files {
        if header.chunk_count(entry) == 1 {
            outputs.push(Output::Whole(AtomicBool::new(false)));
            continue;
        }
        match File::create(destination) {
            Ok(file) => {
                let sized = file.set_len(entry.decompressed_size);
                outputs.push(Output::Chunked(Mutex::new(file)));
                if let Err(e) = sized {
                    result = Err(cant_write(destination, e));
                    break;
                }
            }
            Err(e) => {
                result = Err(cant_write(destination, e));
                break;
            }
        }
    }

    let missing: Vec<AtomicUsize> = files
        .iter()
        .map(|(entry, _)| AtomicUsize::new(header.chunk_count(entry) as usize))
        .collect();
    if result.is_ok() {
        result = run(path, header, &plan, cancel, &|piece, bytes| {
            let destination = &files[piece.output].1;
            match &outputs[piece.output] {
                Output::Whole(created) => File::create(destination).and_then(|mut file| {
                    created.store(true, Ordering::Relaxed);
                    file.write_all(bytes)
                }),
                Output::Chunked(file) => {
                    let mut file = file.lock().unwrap();
                    file.seek(SeekFrom::Start(piece.target))
                        .and_then(|_| file.write_all(bytes))
                }
            }
            .map_err(|e| format!("couldn't write {}: {e}", destination.display()))?;
            if missing[piece.output].fetch_sub(1, Ordering::Relaxed) == 1 {
                on_file();
            }
            Ok(())
        });
    }

    // Closes the files, and keeps which ones exist because of this call.
    let created: Vec<bool> = outputs
        .into_iter()
        .map(|output| match output {
            Output::Whole(created) => created.into_inner(),
            Output::Chunked(_) => true,
        })
        .collect();

    // Check every written file against the hash the archive stores for it.
    if result.is_ok() {
        result = files.par_iter().try_for_each(|(entry, destination)| {
            let actual = hash_file(destination)
                .map_err(|e| invalid(format!("couldn't read {}: {e}", destination.display())))?;
            if actual != entry.hash {
                return Err(hash_mismatch(path, entry.hash, actual));
            }
            Ok(())
        });
    }

    let Err(error) = result else { return Ok(()) };
    for ((_, destination), _) in files.iter().zip(created).filter(|(_, created)| *created) {
        if let Err(e) = std::fs::remove_file(destination) {
            return Err(invalid(format!(
                "{error}; the incomplete file {} couldn't be removed: {e}",
                destination.display()
            )));
        }
    }
    Err(error)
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

/// Reads files from the archive at `path` into memory, checked against their hashes, in the order of `entries`.
pub fn read(
    path: &Path,
    header: &NxHeader,
    entries: &[NxEntry],
    cancel: &AtomicBool,
) -> Result<Vec<Vec<u8>>, ScanError> {
    let plan = plan(header, entries)?;
    let outputs: Vec<Mutex<Vec<u8>>> = entries
        .iter()
        .map(|entry| Mutex::new(vec![0u8; entry.decompressed_size as usize]))
        .collect();
    run(path, header, &plan, cancel, &|piece, bytes| {
        let start = piece.target as usize;
        outputs[piece.output].lock().unwrap()[start..start + bytes.len()].copy_from_slice(bytes);
        Ok(())
    })?;

    outputs
        .into_iter()
        .zip(entries)
        .map(|(output, entry)| {
            let output = output.into_inner().unwrap();
            let actual = xxhash_rust::xxh3::xxh3_64(&output);
            if actual != entry.hash {
                return Err(hash_mismatch(path, entry.hash, actual));
            }
            Ok(output)
        })
        .collect()
}

/// How many decompressed chunks a stream keeps.
const STREAM_CACHE: usize = 4;

/// Reads one file of an archive from any position, a chunk at a time. Keeps the archive open, so the archive can be
/// deleted while the file is being read. The contents can't be checked against the file's hash, because they may
/// never be read as a whole.
pub struct NxStream {
    file: File,
    path: PathBuf,
    entry: NxEntry,
    chunk_size: u64,
    /// The file's own blocks, with their whole decompressed size.
    blocks: Vec<(NxBlock, usize)>,
    /// Newest last.
    cache: Vec<(u64, Vec<u8>)>,
}

impl NxStream {
    pub fn open(path: &Path, header: &NxHeader, entry: &NxEntry) -> Result<NxStream, ScanError> {
        let file = File::open(path)
            .map_err(|e| invalid(format!("couldn't open {}: {e}", path.display())))?;
        let sizes = header.block_sizes();
        let first = entry.first_block_index as usize;
        let blocks = (first..first + header.chunk_count(entry) as usize)
            .map(|block| (header.blocks[block], sizes[block]))
            .collect();
        Ok(NxStream {
            file,
            path: path.to_path_buf(),
            entry: *entry,
            chunk_size: header.chunk_size,
            blocks,
            cache: Vec::new(),
        })
    }

    pub fn size(&self) -> u64 {
        self.entry.decompressed_size
    }

    /// Fills `buffer` from `position`; returns fewer bytes only at the end of the file.
    pub fn read_at(&mut self, position: u64, buffer: &mut [u8]) -> Result<usize, ScanError> {
        let mut done = 0;
        while done < buffer.len() && position + (done as u64) < self.size() {
            let at = position + done as u64;
            let (index, offset) = (at / self.chunk_size, at % self.chunk_size);
            let rest = &self.chunk(index)?[offset as usize..];
            let length = rest.len().min(buffer.len() - done);
            buffer[done..done + length].copy_from_slice(&rest[..length]);
            done += length;
        }
        Ok(done)
    }

    fn chunk(&mut self, index: u64) -> Result<&[u8], ScanError> {
        if let Some(cached) = self.cache.iter().position(|(i, _)| *i == index) {
            let cached = self.cache.remove(cached);
            self.cache.push(cached);
        } else {
            let (block, full_size) = self.blocks[index as usize];
            let offset = self.entry.decompressed_block_offset as usize;
            let length = (self.size() - index * self.chunk_size).min(self.chunk_size) as usize;
            let mut data = decompress_block(&mut self.file, &block, offset + length, full_size)
                .map_err(|e| invalid(format!("{} is damaged: {e}", self.path.display())))?;
            data.drain(..offset);
            if self.cache.len() == STREAM_CACHE {
                self.cache.remove(0);
            }
            self.cache.push((index, data));
        }
        Ok(&self.cache.last().unwrap().1)
    }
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

    fn open(path: &Path) -> NxHeader {
        read_header(&mut File::open(path).unwrap(), path).unwrap()
    }

    fn entry(header: &NxHeader, hash: u64) -> NxEntry {
        *header.entries.iter().find(|e| e.hash == hash).unwrap()
    }

    const TEXT_50001: u64 = 0x98c88b3f769ac2e5;
    const NOISE_40000: u64 = 0x2d7df61349f60527;
    const TEXT_100: u64 = 0x059af33e8da1c8d0;
    const TEXT_3000: u64 = 0x549a7b1fc8753868;

    #[test]
    fn extracts_every_kind_of_block_to_disk_memory_and_streams() {
        for name in ["zstd.nx", "lz4.nx"] {
            let path = fixture(name);
            let header = open(&path);
            let dir = tempfile::tempdir().unwrap();
            let files: Vec<(NxEntry, PathBuf)> = header
                .entries
                .iter()
                .map(|e| (*e, dir.path().join(format!("{:016x}", e.hash))))
                .collect();
            let written = AtomicUsize::new(0);
            extract(&path, &header, &files, &AtomicBool::new(false), &|| {
                written.fetch_add(1, Ordering::Relaxed);
            })
            .unwrap();
            assert_eq!(written.into_inner(), 5);
            let on_disk =
                |hash: u64| std::fs::read(dir.path().join(format!("{hash:016x}"))).unwrap();
            assert_eq!(on_disk(TEXT_50001), text(50_001));
            assert_eq!(on_disk(TEXT_100), text(100));
            assert_eq!(on_disk(TEXT_3000), text(3000));
            assert_eq!(on_disk(NOISE_40000).len(), 40_000);

            let contents = read(
                &path,
                &header,
                &[entry(&header, TEXT_3000), entry(&header, TEXT_50001)],
                &AtomicBool::new(false),
            )
            .unwrap();
            assert_eq!(contents, [text(3000), text(50_001)]);

            for (entry, _) in &files {
                let expected = on_disk(entry.hash);
                let mut stream = NxStream::open(&path, &header, entry).unwrap();
                assert_eq!(stream.size(), expected.len() as u64);
                let mut whole = vec![0; expected.len() + 10];
                assert_eq!(stream.read_at(0, &mut whole).unwrap(), expected.len());
                assert_eq!(whole[..expected.len()], expected);
                // Across a chunk border, backwards, and past the end
                for start in (0..expected.len()).rev().step_by(777) {
                    let mut part = [0; 50];
                    let read = stream.read_at(start as u64, &mut part).unwrap();
                    assert_eq!(read, (expected.len() - start).min(50));
                    assert_eq!(part[..read], expected[start..start + read]);
                }
                assert_eq!(stream.read_at(stream.size(), &mut whole).unwrap(), 0);
            }
        }
    }

    #[test]
    fn reports_damage_and_leaves_no_damaged_files() {
        let dir = tempfile::tempdir().unwrap();
        let copy = dir.path().join("damaged.nx");
        let mut bytes = std::fs::read(fixture("zstd.nx")).unwrap();
        // Flip a byte inside the stored (uncompressed) chunk of the 40000-byte file.
        bytes[20480 + 100] ^= 0xFF;
        std::fs::write(&copy, &bytes).unwrap();
        let header = open(&copy);
        let never = AtomicBool::new(false);

        let error = read(&copy, &header, &[entry(&header, NOISE_40000)], &never).unwrap_err();
        assert!(error.to_string().contains("damaged"), "{error}");

        let files = [
            (entry(&header, NOISE_40000), dir.path().join("noise")),
            (entry(&header, TEXT_100), dir.path().join("text")),
        ];
        let error = extract(&copy, &header, &files, &never, &|| {}).unwrap_err();
        assert!(error.to_string().contains("damaged"), "{error}");
        assert_eq!(std::fs::read_dir(dir.path()).unwrap().count(), 1);

        std::fs::write(&copy, b"NXUS").unwrap();
        assert!(read_header(&mut File::open(&copy).unwrap(), &copy).is_err());
        std::fs::write(&copy, b"not an archive at all").unwrap();
        assert!(read_header(&mut File::open(&copy).unwrap(), &copy).is_err());
    }

    #[test]
    fn a_file_that_cant_be_written_stays_and_the_others_are_removed() {
        let path = fixture("zstd.nx");
        let header = open(&path);
        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir(dir.path().join("in-the-way")).unwrap();
        let files = [
            (entry(&header, TEXT_50001), dir.path().join("big")),
            (entry(&header, TEXT_100), dir.path().join("in-the-way")),
        ];
        extract(&path, &header, &files, &AtomicBool::new(false), &|| {}).unwrap_err();
        assert!(dir.path().join("in-the-way").is_dir());
        assert!(!dir.path().join("big").exists());
    }
}
