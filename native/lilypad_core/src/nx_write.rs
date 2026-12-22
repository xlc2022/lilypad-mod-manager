//! Writer for Nx archives (see [`crate::nx`] for the layout), producing archives the .NET `NexusMods.Archives.Nx`
//! library reads exactly like its own: same header and table of contents encoding, blocks on 4096-byte
//! boundaries, chunked files first, then small files packed into SOLID blocks, zstd at the same levels as the
//! .NET defaults, and a block stored as is when compressing doesn't make it smaller.
//!
//! [`repack`] writes a smaller copy of an archive, with only some of its files. Blocks that are still needed whole
//! are copied as they are stored; only SOLID blocks that lose some of their files are compressed again.

use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

use rayon::prelude::*;
use xxhash_rust::xxh3::Xxh3;

use crate::fingerprint::ScanError;
use crate::nx::{self, NxHeader, COPY, ZSTD};

/// Behind the name of an archive until it is complete.
pub const UNFINISHED: &str = ".writing";

const PAGE: u64 = 4096;
const VERSION: u32 = 1;
/// The .NET packer's defaults (`PackerSettings`).
pub const DEFAULT_BLOCK_SIZE: u64 = 1_048_575;
pub const DEFAULT_CHUNK_SIZE: u64 = 1_048_576;
const SOLID_LEVEL: i32 = 16;
const CHUNKED_LEVEL: i32 = 9;
/// `DecompressedBlockOffset` is 26 bits, so a SOLID block can't be 64 MiB or more.
const MAX_SOLID_BLOCK: u64 = (1 << 26) - 1;

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

/// A file to store.
#[derive(Debug, Clone)]
pub struct WriteFile {
    /// Expected xxHash3. The write fails if the contents don't match.
    pub hash: u64,
    /// The file to store.
    pub source: PathBuf,
    /// The name stored in the archive (the file store uses the hash).
    pub name: String,
}

/// An open archive that files are taken from.
struct Origin<'a> {
    path: &'a Path,
    header: &'a NxHeader,
    block_sizes: Vec<usize>,
}

enum Source {
    Disk(PathBuf),
    /// Part of a SOLID block of the [`Origin`].
    Block {
        block: usize,
        offset: usize,
    },
}

struct Input {
    hash: u64,
    source: Source,
    size: u64,
    name_index: u32,
}

/// What goes into one block.
enum BlockPlan {
    /// One chunk of a large file.
    Chunk {
        input: usize,
        offset: u64,
        length: u64,
    },
    /// Several small files, one after the other.
    Solid { inputs: Vec<usize>, length: u64 },
    /// A block of the [`Origin`], copied as it is stored.
    Stored { block: usize },
}

struct Entry {
    hash: u64,
    size: u64,
    block_offset: u32,
    name_index: u32,
    first_block: u32,
}

fn chunk_bits(chunk_size: u64) -> Result<u32, ScanError> {
    if !chunk_size.is_power_of_two() || chunk_size < 512 {
        return Err(invalid(
            "the chunk size must be a power of two of at least 512",
        ));
    }
    let bits = chunk_size.trailing_zeros() - 9;
    if bits > 31 {
        return Err(invalid("the chunk size is too large"));
    }
    Ok(bits)
}

fn read_range(path: &Path, offset: u64, length: u64, into: &mut Vec<u8>) -> Result<(), ScanError> {
    let mut file =
        File::open(path).map_err(|e| invalid(format!("couldn't read {}: {e}", path.display())))?;
    file.seek(SeekFrom::Start(offset))
        .map_err(|e| invalid(format!("couldn't read {}: {e}", path.display())))?;
    let start = into.len();
    into.resize(start + length as usize, 0);
    file.read_exact(&mut into[start..]).map_err(|e| {
        invalid(format!(
            "couldn't read {} (did it change?): {e}",
            path.display()
        ))
    })
}

fn hash_file(path: &Path, cancel: &AtomicBool) -> Result<u64, ScanError> {
    let mut file =
        File::open(path).map_err(|e| invalid(format!("couldn't read {}: {e}", path.display())))?;
    let mut hasher = Xxh3::new();
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err(ScanError::Cancelled);
        }
        let read = file
            .read(&mut buffer)
            .map_err(|e| invalid(format!("couldn't read {}: {e}", path.display())))?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.digest())
}

/// Compresses a block, or keeps it as is when compressing doesn't make it smaller.
fn compress(data: Vec<u8>, level: i32) -> Result<(u8, Vec<u8>), ScanError> {
    let compressed = zstd::bulk::compress(&data, level)
        .map_err(|e| invalid(format!("compression failed: {e}")))?;
    if compressed.len() < data.len() {
        Ok((ZSTD, compressed))
    } else {
        Ok((COPY, data))
    }
}

/// Everything an archive will hold, decided before anything is written.
struct ArchivePlan<'a> {
    chunk_size: u64,
    /// Sorted; each entry points at its name's position.
    names: Vec<&'a str>,
    inputs: Vec<Input>,
    entries: Vec<Entry>,
    blocks: Vec<BlockPlan>,
    origin: Option<Origin<'a>>,
}

impl ArchivePlan<'_> {
    /// Packs small files into SOLID blocks of up to `block_size` bytes, in the order given.
    fn add_solid_blocks(&mut self, order: &[usize], block_size: u64) {
        let mut current: Vec<usize> = Vec::new();
        let mut length = 0u64;
        for index in order {
            let input = &self.inputs[*index];
            if !current.is_empty() && length + input.size > block_size {
                self.blocks.push(BlockPlan::Solid {
                    inputs: std::mem::take(&mut current),
                    length,
                });
                length = 0;
            }
            self.entries.push(Entry {
                hash: input.hash,
                size: input.size,
                block_offset: length as u32,
                name_index: input.name_index,
                first_block: self.blocks.len() as u32,
            });
            current.push(*index);
            length += input.size;
        }
        if !current.is_empty() {
            self.blocks.push(BlockPlan::Solid {
                inputs: current,
                length,
            });
        }
    }
}

/// Writes an archive holding `files`. The output appears only when complete and checked; a failure leaves nothing
/// behind.
pub fn write(output: &Path, files: &[WriteFile], cancel: &AtomicBool) -> Result<(), ScanError> {
    write_with(
        output,
        files,
        DEFAULT_BLOCK_SIZE,
        DEFAULT_CHUNK_SIZE,
        cancel,
    )
}

fn write_with(
    output: &Path,
    files: &[WriteFile],
    block_size: u64,
    chunk_size: u64,
    cancel: &AtomicBool,
) -> Result<(), ScanError> {
    let block_size = block_size.min(MAX_SOLID_BLOCK);
    if block_size == 0 || block_size >= chunk_size {
        return Err(invalid(
            "the block size must be smaller than the chunk size",
        ));
    }
    let mut names: Vec<&str> = files.iter().map(|f| f.name.as_str()).collect();
    names.sort_unstable();
    names.dedup();
    if names.len() != files.len() {
        return Err(invalid("two files have the same name"));
    }

    let mut inputs = Vec::with_capacity(files.len());
    for file in files {
        let size = std::fs::metadata(&file.source)
            .map_err(|e| invalid(format!("couldn't read {}: {e}", file.source.display())))?
            .len();
        inputs.push(Input {
            hash: file.hash,
            source: Source::Disk(file.source.clone()),
            size,
            name_index: names.binary_search(&file.name.as_str()).unwrap() as u32,
        });
    }

    // Plan the blocks: large files as chunks first, then small files by size into SOLID blocks.
    let mut blocks: Vec<BlockPlan> = Vec::new();
    let mut entries: Vec<Entry> = Vec::with_capacity(inputs.len());
    let mut large: Vec<usize> = (0..inputs.len())
        .filter(|i| inputs[*i].size > block_size)
        .collect();
    large.sort_by_key(|i| std::cmp::Reverse(inputs[*i].size));
    for index in large {
        let input = &inputs[index];
        entries.push(Entry {
            hash: input.hash,
            size: input.size,
            block_offset: 0,
            name_index: input.name_index,
            first_block: blocks.len() as u32,
        });
        let mut offset = 0;
        while offset < input.size {
            let length = (input.size - offset).min(chunk_size);
            blocks.push(BlockPlan::Chunk {
                input: index,
                offset,
                length,
            });
            offset += length;
        }
    }
    let mut small: Vec<usize> = (0..inputs.len())
        .filter(|i| inputs[*i].size <= block_size)
        .collect();
    small.sort_by_key(|i| (inputs[*i].size, inputs[*i].name_index));
    let mut plan = ArchivePlan {
        chunk_size,
        names,
        inputs,
        entries,
        blocks,
        origin: None,
    };
    plan.add_solid_blocks(&small, block_size);
    write_planned(output, &plan, cancel)
}

/// Writes a copy of the archive at `path` that holds only its files in `keep` (at least one) to `output`. The output
/// appears only when complete; a failure leaves nothing behind, and the original is never changed.
pub fn repack(
    path: &Path,
    header: &NxHeader,
    keep: &HashSet<u64>,
    output: &Path,
    cancel: &AtomicBool,
) -> Result<(), ScanError> {
    // An archive can list the same contents under several names; one is enough.
    let mut seen = HashSet::new();
    let kept: Vec<&nx::NxEntry> = header
        .entries
        .iter()
        .filter(|e| keep.contains(&e.hash) && seen.insert(e.hash))
        .collect();
    if kept.is_empty() {
        return Err(invalid("there is nothing to keep"));
    }

    let name_of = |entry: &nx::NxEntry| {
        header
            .paths
            .get(entry.file_path_index as usize)
            .map(String::as_str)
            .ok_or_else(|| invalid(format!("{}: a file has no name", path.display())))
    };
    let mut names = kept
        .iter()
        .map(|entry| name_of(entry))
        .collect::<Result<Vec<_>, _>>()?;
    names.sort_unstable();
    names.dedup();

    // A block can be copied if every byte in it is still needed.
    let mut stored_bytes = vec![0u64; header.blocks.len()];
    let mut kept_bytes = vec![0u64; header.blocks.len()];
    let mut all = HashSet::new();
    for entry in header.entries.iter().filter(|e| e.decompressed_size > 0) {
        let first = entry.first_block_index as usize;
        if header.chunk_count(entry) == 1
            && all.insert((entry.first_block_index, entry.decompressed_block_offset))
        {
            stored_bytes[first] += entry.decompressed_size;
        }
    }
    for entry in kept.iter().filter(|e| e.decompressed_size > 0) {
        if header.chunk_count(entry) == 1 {
            kept_bytes[entry.first_block_index as usize] += entry.decompressed_size;
        }
    }

    let mut plan = ArchivePlan {
        chunk_size: header.chunk_size,
        names,
        inputs: Vec::new(),
        entries: Vec::with_capacity(kept.len()),
        blocks: Vec::new(),
        origin: Some(Origin {
            path,
            header,
            block_sizes: header.block_sizes(),
        }),
    };
    let mut copied: HashMap<usize, u32> = HashMap::new();
    let mut rest: Vec<&nx::NxEntry> = Vec::new();
    for entry in kept {
        let first = entry.first_block_index as usize;
        let chunks = header.chunk_count(entry) as usize;
        let is_whole = chunks > 1 || (chunks == 1 && kept_bytes[first] == stored_bytes[first]);
        if !is_whole {
            rest.push(entry);
            continue;
        }
        let first_block = *copied.entry(first).or_insert_with(|| {
            let new = plan.blocks.len() as u32;
            plan.blocks
                .extend((first..first + chunks).map(|block| BlockPlan::Stored { block }));
            new
        });
        plan.entries.push(Entry {
            hash: entry.hash,
            size: entry.decompressed_size,
            block_offset: entry.decompressed_block_offset,
            name_index: plan.names.binary_search(&name_of(entry)?).unwrap() as u32,
            first_block,
        });
    }

    // Neighbours stay together, so that each old block is decompressed about once.
    rest.sort_by_key(|e| (e.first_block_index, e.decompressed_block_offset));
    for entry in rest {
        plan.inputs.push(Input {
            hash: entry.hash,
            source: Source::Block {
                block: entry.first_block_index as usize,
                offset: entry.decompressed_block_offset as usize,
            },
            size: entry.decompressed_size,
            name_index: plan.names.binary_search(&name_of(entry)?).unwrap() as u32,
        });
    }
    let order: Vec<usize> = (0..plan.inputs.len()).collect();
    plan.add_solid_blocks(&order, DEFAULT_BLOCK_SIZE.min(header.chunk_size - 1));
    write_planned(output, &plan, cancel)
}

/// Writes a planned archive to a temporary file next to `output` and renames it when it is complete.
fn write_planned(
    output: &Path,
    plan: &ArchivePlan<'_>,
    cancel: &AtomicBool,
) -> Result<(), ScanError> {
    let chunk_bits = chunk_bits(plan.chunk_size)?;
    let ArchivePlan {
        names,
        entries,
        blocks,
        ..
    } = plan;
    if entries.len() >= 1 << 20 {
        return Err(invalid("too many files for one archive"));
    }
    if blocks.len() >= 1 << 18 {
        return Err(invalid("too many blocks for one archive"));
    }

    // The table of contents has a fixed size once the names are compressed, so the blocks can be written
    // after a reserved header and the header filled in at the end.
    let mut pool = Vec::new();
    for name in names {
        pool.extend_from_slice(name.as_bytes());
        pool.push(0);
    }
    let pool = zstd::bulk::compress(&pool, SOLID_LEVEL)
        .map_err(|e| invalid(format!("compression failed: {e}")))?;
    if pool.len() >= 1 << 24 {
        return Err(invalid("the file names don't fit in one archive"));
    }
    let large_files = entries.iter().any(|e| e.size > u32::MAX as u64);
    let entry_size = if large_files { 24 } else { 20 };
    let toc_size = 8 + 8 + entries.len() * entry_size + blocks.len() * 4 + pool.len();
    let pages = (toc_size as u64).div_ceil(PAGE);
    if pages > u16::MAX as u64 {
        return Err(invalid("the table of contents is too large"));
    }
    let header_size = pages * PAGE;

    let temp = {
        let mut name = output.file_name().unwrap_or_default().to_os_string();
        name.push(UNFINISHED);
        output.with_file_name(name)
    };
    let result = write_blocks(&temp, plan, header_size, cancel).and_then(|block_headers| {
        let mut header = Vec::with_capacity(header_size as usize);
        header.extend_from_slice(b"NXUS");
        let packed: u32 = (VERSION << 25) | (chunk_bits << 20) | ((pages as u32) << 4);
        header.extend_from_slice(&packed.to_le_bytes());
        let toc: u64 = ((large_files as u64) << 62)
            | ((pool.len() as u64) << 38)
            | ((blocks.len() as u64) << 20)
            | entries.len() as u64;
        header.extend_from_slice(&toc.to_le_bytes());
        for entry in entries {
            header.extend_from_slice(&entry.hash.to_le_bytes());
            if large_files {
                header.extend_from_slice(&entry.size.to_le_bytes());
            } else {
                header.extend_from_slice(&(entry.size as u32).to_le_bytes());
            }
            let packed: u64 = ((entry.block_offset as u64) << 38)
                | ((entry.name_index as u64) << 18)
                | entry.first_block as u64;
            header.extend_from_slice(&packed.to_le_bytes());
        }
        for (compression, size) in &block_headers {
            header.extend_from_slice(&((size << 3) | *compression as u32).to_le_bytes());
        }
        header.extend_from_slice(&pool);
        header.resize(header_size as usize, 0);

        let mut file = std::fs::OpenOptions::new()
            .write(true)
            .open(&temp)
            .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
        file.write_all(&header)
            .and_then(|_| file.sync_all())
            .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
        drop(file);
        std::fs::rename(&temp, output)
            .map_err(|e| invalid(format!("couldn't create {}: {e}", output.display())))
    });
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}

/// Compresses and writes the blocks after the reserved header, in order, a window at a time so memory stays
/// bounded. Also checks every file against its expected hash. Returns each block's compression and size.
fn write_blocks(
    temp: &Path,
    plan: &ArchivePlan<'_>,
    header_size: u64,
    cancel: &AtomicBool,
) -> Result<Vec<(u8, u32)>, ScanError> {
    let ArchivePlan {
        inputs,
        blocks,
        origin,
        ..
    } = plan;

    // Chunked files are hashed on their own (their chunks are compressed separately); small files are hashed
    // as their block is built.
    let check_large = || -> Result<(), ScanError> {
        blocks.par_iter().try_for_each(|block| {
            let BlockPlan::Chunk {
                input, offset: 0, ..
            } = block
            else {
                return Ok(());
            };
            let input = &inputs[*input];
            let Source::Disk(path) = &input.source else {
                return Ok(());
            };
            let actual = hash_file(path, cancel)?;
            if actual != input.hash {
                return Err(mismatch(path, input.hash, actual));
            }
            Ok(())
        })
    };

    let file = File::create(temp)
        .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
    let mut writer = BufWriter::with_capacity(1 << 20, file);
    writer
        .seek(SeekFrom::Start(header_size))
        .map_err(|e| invalid(e.to_string()))?;
    let mut position = header_size;
    let mut headers = Vec::with_capacity(blocks.len());

    let window = rayon::current_num_threads().max(1) * 2;
    let (hash_result, write_result) = rayon::join(check_large, || -> Result<(), ScanError> {
        for group in blocks.chunks(window) {
            let compressed: Vec<(u8, Vec<u8>)> = group
                .par_iter()
                .map(|block| {
                    if cancel.load(Ordering::Relaxed) {
                        return Err(ScanError::Cancelled);
                    }
                    let (data, level) = match block {
                        BlockPlan::Chunk {
                            input,
                            offset,
                            length,
                        } => {
                            let mut data = Vec::with_capacity(*length as usize);
                            let Source::Disk(path) = &inputs[*input].source else {
                                return Err(invalid("chunks can only be read from disk"));
                            };
                            read_range(path, *offset, *length, &mut data)?;
                            (data, CHUNKED_LEVEL)
                        }
                        BlockPlan::Solid {
                            inputs: members,
                            length,
                        } => {
                            let mut data = Vec::with_capacity(*length as usize);
                            let mut old_block: Option<(usize, Vec<u8>)> = None;
                            for member in members {
                                let input = &inputs[*member];
                                let start = data.len();
                                let path = match &input.source {
                                    Source::Disk(path) => {
                                        read_range(path, 0, input.size, &mut data)?;
                                        path.as_path()
                                    }
                                    Source::Block { .. } if input.size == 0 => continue,
                                    Source::Block { block, offset } => {
                                        let origin = origin.as_ref().unwrap();
                                        if old_block.as_ref().is_none_or(|(b, _)| b != block) {
                                            old_block = Some((*block, origin.block(*block)?));
                                        }
                                        let old = &old_block.as_ref().unwrap().1;
                                        data.extend_from_slice(
                                            &old[*offset..*offset + input.size as usize],
                                        );
                                        origin.path
                                    }
                                };
                                let actual = xxhash_rust::xxh3::xxh3_64(&data[start..]);
                                if actual != input.hash {
                                    return Err(mismatch(path, input.hash, actual));
                                }
                            }
                            (data, SOLID_LEVEL)
                        }
                        BlockPlan::Stored { block } => {
                            let origin = origin.as_ref().unwrap();
                            return origin.stored_block(*block);
                        }
                    };
                    compress(data, level)
                })
                .collect::<Result<_, _>>()?;

            for (compression, data) in compressed {
                writer
                    .write_all(&data)
                    .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
                let end = position + data.len() as u64;
                let aligned = end.div_ceil(PAGE) * PAGE;
                writer
                    .write_all(&vec![0u8; (aligned - end) as usize])
                    .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
                headers.push((compression, data.len() as u32));
                position = aligned;
            }
        }
        Ok(())
    });
    hash_result?;
    write_result?;
    writer
        .flush()
        .map_err(|e| invalid(format!("couldn't write {}: {e}", temp.display())))?;
    if cancel.load(Ordering::Relaxed) {
        return Err(ScanError::Cancelled);
    }
    Ok(headers)
}

fn mismatch(path: &Path, expected: u64, actual: u64) -> ScanError {
    invalid(format!(
        "{} doesn't match its hash: expected {expected:016x}, got {actual:016x}",
        path.display()
    ))
}

impl Origin<'_> {
    fn open(&self) -> Result<File, ScanError> {
        File::open(self.path)
            .map_err(|e| invalid(format!("couldn't read {}: {e}", self.path.display())))
    }

    /// A decompressed block.
    fn block(&self, index: usize) -> Result<Vec<u8>, ScanError> {
        // Empty files can point past the last block.
        let Some(block) = self.header.blocks.get(index) else {
            return Ok(Vec::new());
        };
        let size = self.block_sizes[index];
        nx::decompress_block(&mut self.open()?, block, size, size)
            .map_err(|e| invalid(format!("{} is damaged: {e}", self.path.display())))
    }

    /// A block as it is stored, with its compression.
    fn stored_block(&self, index: usize) -> Result<(u8, Vec<u8>), ScanError> {
        let block = &self.header.blocks[index];
        nx::read_block(&mut self.open()?, block)
            .map(|bytes| (block.compression, bytes))
            .map_err(|e| invalid(format!("{}: {e}", self.path.display())))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::nx::read_header;

    fn read_all(path: &Path, hashes: &[u64]) -> Vec<Vec<u8>> {
        let header = read_header(&mut File::open(path).unwrap(), path).unwrap();
        let entries: Vec<nx::NxEntry> = hashes
            .iter()
            .map(|hash| *header.entries.iter().find(|e| e.hash == *hash).unwrap())
            .collect();
        nx::read(path, &header, &entries, &AtomicBool::new(false)).unwrap()
    }

    fn hash(bytes: &[u8]) -> u64 {
        xxhash_rust::xxh3::xxh3_64(bytes)
    }

    fn noise(length: usize, seed: u64) -> Vec<u8> {
        let mut state = seed.wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1;
        (0..length)
            .map(|_| {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                state as u8
            })
            .collect()
    }

    fn text(length: usize, seed: usize) -> Vec<u8> {
        (0..length).map(|i| b'a' + (i * seed % 23) as u8).collect()
    }

    /// Small files in several solid blocks, an empty one, and chunked ones.
    fn contents() -> Vec<Vec<u8>> {
        let mut contents: Vec<Vec<u8>> = (1..=30).map(|i| text(i * 97, i)).collect();
        contents.push(noise(5000, 1));
        contents.push(Vec::new());
        contents.push(noise(70_000, 2)); // chunked, stored
        contents.push(text(100_001, 3)); // chunked, compressed
        contents.push(noise(16_384, 4)); // exactly one chunk
        contents
    }

    fn write_small_blocks(dir: &Path, contents: &[Vec<u8>]) -> PathBuf {
        let files: Vec<WriteFile> = contents
            .iter()
            .enumerate()
            .map(|(i, bytes)| {
                let source = dir.join(format!("in{i}"));
                std::fs::write(&source, bytes).unwrap();
                WriteFile {
                    hash: hash(bytes),
                    source,
                    name: format!("{:016x}", hash(bytes)),
                }
            })
            .collect();
        let output = dir.join("out.nx");
        write_with(&output, &files, 4096, 16384, &AtomicBool::new(false)).unwrap();
        output
    }

    #[test]
    fn writes_archives_the_reader_reads_back_exactly() {
        let dir = tempfile::tempdir().unwrap();
        let contents = contents();
        let output = write_small_blocks(dir.path(), &contents);
        assert_eq!(std::fs::metadata(&output).unwrap().len() % 4096, 0);

        let header = read_header(&mut File::open(&output).unwrap(), &output).unwrap();
        assert_eq!(header.entries.len(), contents.len());
        assert_eq!(header.chunk_size, 16384);
        assert!(header.blocks.iter().any(|b| b.compression == COPY));
        assert!(header.blocks.iter().any(|b| b.compression == ZSTD));

        let hashes: Vec<u64> = contents.iter().map(|c| hash(c)).collect();
        assert_eq!(read_all(&output, &hashes), contents);
    }

    #[test]
    fn refuses_a_file_that_doesnt_match_its_hash_and_leaves_nothing() {
        let dir = tempfile::tempdir().unwrap();
        for size in [10usize, 50_000] {
            let source = dir.path().join("in");
            std::fs::write(&source, text(size, 1)).unwrap();
            let output = dir.path().join("out.nx");
            let file = WriteFile {
                hash: 1,
                source,
                name: "x".into(),
            };
            let error =
                write_with(&output, &[file], 4096, 16384, &AtomicBool::new(false)).unwrap_err();
            assert!(error.to_string().contains("doesn't match"), "{error}");
            assert!(!output.exists());
            assert_eq!(std::fs::read_dir(dir.path()).unwrap().count(), 1);
        }
    }

    #[test]
    fn repacks_any_selection_of_files() {
        let dir = tempfile::tempdir().unwrap();
        let contents = contents();
        let archive = write_small_blocks(dir.path(), &contents);
        let header = read_header(&mut File::open(&archive).unwrap(), &archive).unwrap();
        let output = dir.path().join("smaller.nx");

        type Selection = fn(usize, &[u8]) -> bool;
        let selections: [Selection; 6] = [
            |_, _| true,
            |i, _| i % 2 == 0,
            |i, _| i != 3,
            |_, c| c.len() > 16_384,
            |_, c| c.is_empty(),
            |_, c| c.len() == 97,
        ];
        for select in selections {
            let kept: Vec<Vec<u8>> = contents
                .iter()
                .enumerate()
                .filter(|(i, c)| select(*i, c))
                .map(|(_, c)| c.clone())
                .collect();
            let hashes: Vec<u64> = kept.iter().map(|c| hash(c)).collect();
            let keep = hashes.iter().copied().collect();
            repack(&archive, &header, &keep, &output, &AtomicBool::new(false)).unwrap();

            let new = read_header(&mut File::open(&output).unwrap(), &output).unwrap();
            assert_eq!(new.entries.len(), kept.len());
            for entry in &new.entries {
                let name = &new.paths[entry.file_path_index as usize];
                assert_eq!(*name, format!("{:016x}", entry.hash));
            }
            assert_eq!(read_all(&output, &hashes), kept);
        }
    }

    #[test]
    fn repacks_archives_of_the_dotnet_library() {
        for name in ["zstd.nx", "lz4.nx"] {
            let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                .join("tests/fixtures/nx")
                .join(name);
            let header = read_header(&mut File::open(&path).unwrap(), &path).unwrap();
            let dir = tempfile::tempdir().unwrap();
            let output = dir.path().join("smaller.nx");
            for dropped in &header.entries {
                let kept: Vec<u64> = header
                    .entries
                    .iter()
                    .map(|e| e.hash)
                    .filter(|h| *h != dropped.hash)
                    .collect();
                let keep = kept.iter().copied().collect();
                repack(&path, &header, &keep, &output, &AtomicBool::new(false)).unwrap();
                assert_eq!(read_all(&output, &kept), read_all(&path, &kept));
                let new = read_header(&mut File::open(&output).unwrap(), &output).unwrap();
                assert!(new.entries.iter().all(|e| e.hash != dropped.hash));
            }
        }
    }
}
