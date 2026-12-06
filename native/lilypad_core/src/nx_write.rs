//! Writer for Nx archives (see [`crate::nx`] for the layout), producing archives the .NET `NexusMods.Archives.Nx`
//! library reads exactly like its own: same header and table of contents encoding, blocks on 4096-byte
//! boundaries, chunked files first, then small files packed into SOLID blocks, zstd at the same levels as the
//! .NET defaults, and a block stored as is when compressing doesn't make it smaller.

use std::fs::File;
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use xxhash_rust::xxh3::Xxh3;

use crate::fingerprint::{Progress, ScanError};

const PAGE: u64 = 4096;
const VERSION: u32 = 1;
/// The .NET packer's defaults (`PackerSettings`).
pub const DEFAULT_BLOCK_SIZE: u64 = 1_048_575;
pub const DEFAULT_CHUNK_SIZE: u64 = 1_048_576;
const SOLID_LEVEL: i32 = 16;
const CHUNKED_LEVEL: i32 = 9;
/// `DecompressedBlockOffset` is 26 bits, so a SOLID block can't be 64 MiB or more.
const MAX_SOLID_BLOCK: u64 = (1 << 26) - 1;
const COPY: u8 = 0;
const ZSTD: u8 = 1;

fn invalid(message: impl Into<String>) -> ScanError {
    ScanError::Invalid(message.into())
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WriteFile {
    /// Expected xxHash3, as 16 hex digits. The write fails if the contents don't match.
    pub hash: String,
    /// The file to store.
    pub source: String,
    /// The name stored in the archive (the file store uses the hash).
    pub name: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WriteRequest {
    pub output: String,
    pub files: Vec<WriteFile>,
    /// Defaults to the .NET packer's.
    #[serde(default)]
    pub block_size: Option<u64>,
    #[serde(default)]
    pub chunk_size: Option<u64>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WriteResult {
    pub files: u64,
    pub blocks: u64,
    pub archive_size: u64,
}

struct Input {
    hash: u64,
    path: PathBuf,
    size: u64,
    name_index: u32,
    /// Larger than the block size: stored as chunks.
    chunked: bool,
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

/// Writes an archive holding `request.files`. The output appears only when complete and checked; a failure
/// leaves nothing behind.
pub fn write(
    request: &WriteRequest,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<WriteResult, ScanError> {
    let block_size = request
        .block_size
        .unwrap_or(DEFAULT_BLOCK_SIZE)
        .min(MAX_SOLID_BLOCK);
    let chunk_size = request.chunk_size.unwrap_or(DEFAULT_CHUNK_SIZE);
    let chunk_bits = chunk_bits(chunk_size)?;
    if block_size == 0 || block_size >= chunk_size {
        return Err(invalid(
            "the block size must be smaller than the chunk size",
        ));
    }
    if request.files.len() >= 1 << 20 {
        return Err(invalid("too many files for one archive"));
    }

    // Names are stored sorted; each entry points at its name's position.
    let mut names: Vec<&str> = request.files.iter().map(|f| f.name.as_str()).collect();
    names.sort_unstable();
    names.dedup();
    if names.len() != request.files.len() {
        return Err(invalid("two files have the same name"));
    }

    let mut inputs = Vec::with_capacity(request.files.len());
    for file in &request.files {
        let hash = u64::from_str_radix(&file.hash, 16)
            .map_err(|_| invalid(format!("bad hash `{}`", file.hash)))?;
        let path = PathBuf::from(&file.source);
        let size = std::fs::metadata(&path)
            .map_err(|e| invalid(format!("couldn't read {}: {e}", path.display())))?
            .len();
        let name_index = names.binary_search(&file.name.as_str()).unwrap() as u32;
        inputs.push(Input {
            hash,
            path,
            size,
            name_index,
            chunked: size > block_size,
        });
    }

    // Plan the blocks: large files as chunks first, then small files by size into SOLID blocks.
    let mut blocks: Vec<BlockPlan> = Vec::new();
    let mut entries: Vec<Entry> = Vec::with_capacity(inputs.len());
    let mut large: Vec<usize> = (0..inputs.len()).filter(|i| inputs[*i].chunked).collect();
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
    let mut small: Vec<usize> = (0..inputs.len()).filter(|i| !inputs[*i].chunked).collect();
    small.sort_by_key(|i| (inputs[*i].size, inputs[*i].name_index));
    let mut current: Vec<usize> = Vec::new();
    let mut current_length = 0u64;
    for index in small {
        let size = inputs[index].size;
        if !current.is_empty() && current_length + size > block_size {
            blocks.push(BlockPlan::Solid {
                inputs: std::mem::take(&mut current),
                length: current_length,
            });
            current_length = 0;
        }
        entries.push(Entry {
            hash: inputs[index].hash,
            size,
            block_offset: current_length as u32,
            name_index: inputs[index].name_index,
            first_block: blocks.len() as u32,
        });
        current.push(index);
        current_length += size;
    }
    if !current.is_empty() {
        blocks.push(BlockPlan::Solid {
            inputs: current,
            length: current_length,
        });
    }
    if blocks.len() >= 1 << 18 {
        return Err(invalid("too many blocks for one archive"));
    }

    // The table of contents has a fixed size once the names are compressed, so the blocks can be written
    // after a reserved header and the header filled in at the end.
    let mut pool = Vec::new();
    for name in &names {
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

    let output = PathBuf::from(&request.output);
    let temp = {
        let mut name = output.file_name().unwrap_or_default().to_os_string();
        name.push(".writing");
        output.with_file_name(name)
    };
    let result = write_blocks(&temp, &inputs, &blocks, header_size, cancel, report).and_then(
        |block_headers| {
            let mut header = Vec::with_capacity(header_size as usize);
            header.extend_from_slice(b"NXUS");
            let packed: u32 = (VERSION << 25) | (chunk_bits << 20) | ((pages as u32) << 4);
            header.extend_from_slice(&packed.to_le_bytes());
            let toc: u64 = ((large_files as u64) << 62)
                | ((pool.len() as u64) << 38)
                | ((blocks.len() as u64) << 20)
                | entries.len() as u64;
            header.extend_from_slice(&toc.to_le_bytes());
            for entry in &entries {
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
            let archive_size = file.metadata().map_err(|e| invalid(e.to_string()))?.len();
            drop(file);
            std::fs::rename(&temp, &output)
                .map_err(|e| invalid(format!("couldn't create {}: {e}", output.display())))?;
            Ok(WriteResult {
                files: entries.len() as u64,
                blocks: blocks.len() as u64,
                archive_size,
            })
        },
    );
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}

/// Compresses and writes the blocks after the reserved header, in order, a window at a time so memory stays
/// bounded. Also checks every file against its expected hash. Returns each block's compression and size.
fn write_blocks(
    temp: &Path,
    inputs: &[Input],
    blocks: &[BlockPlan],
    header_size: u64,
    cancel: &AtomicBool,
    report: &(dyn Fn(Progress) + Sync),
) -> Result<Vec<(u8, u32)>, ScanError> {
    let bytes_total: u64 = inputs.iter().map(|i| i.size).sum();
    let bytes_done = AtomicU64::new(0);
    let tick = |done: u64| {
        report(Progress {
            files_done: 0,
            files_total: inputs.len() as u64,
            bytes_done: done,
            bytes_total,
        })
    };
    tick(0);

    // Chunked files are hashed on their own (their chunks are compressed separately); small files are hashed
    // as their block is built.
    let check_large = || -> Result<(), ScanError> {
        inputs
            .par_iter()
            .filter(|i| i.chunked)
            .try_for_each(|input| {
                let actual = hash_file(&input.path, cancel)?;
                if actual != input.hash {
                    return Err(mismatch(input, actual));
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
                            read_range(&inputs[*input].path, *offset, *length, &mut data)?;
                            (data, CHUNKED_LEVEL)
                        }
                        BlockPlan::Solid {
                            inputs: members,
                            length,
                        } => {
                            let mut data = Vec::with_capacity(*length as usize);
                            for member in members {
                                let input = &inputs[*member];
                                let start = data.len();
                                read_range(&input.path, 0, input.size, &mut data)?;
                                let actual = xxhash_rust::xxh3::xxh3_64(&data[start..]);
                                if actual != input.hash {
                                    return Err(mismatch(input, actual));
                                }
                            }
                            (data, SOLID_LEVEL)
                        }
                    };
                    let length = data.len() as u64;
                    let result = compress(data, level)?;
                    tick(bytes_done.fetch_add(length, Ordering::Relaxed) + length);
                    Ok(result)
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

fn mismatch(input: &Input, actual: u64) -> ScanError {
    invalid(format!(
        "{} doesn't match its hash: expected {:016x}, got {actual:016x}",
        input.path.display(),
        input.hash
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::nx::{self, read_header};

    fn no_report(_: Progress) {}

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

    #[test]
    fn writes_archives_the_reader_reads_back_exactly() {
        let dir = tempfile::tempdir().unwrap();
        let mut contents = Vec::new();
        for i in 1..=30 {
            contents.push(text(i * 97, i));
        }
        contents.push(noise(5000, 1));
        contents.push(Vec::new());
        contents.push(noise(70_000, 2)); // chunked, stored
        contents.push(text(100_001, 3)); // chunked, compressed
        contents.push(noise(16_384, 4)); // exactly one chunk

        let files: Vec<WriteFile> = contents
            .iter()
            .enumerate()
            .map(|(i, bytes)| {
                let source = dir.path().join(format!("in{i}"));
                std::fs::write(&source, bytes).unwrap();
                let hash = format!("{:016x}", xxhash_rust::xxh3::xxh3_64(bytes));
                WriteFile {
                    hash: hash.clone(),
                    source: source.to_string_lossy().into_owned(),
                    name: hash,
                }
            })
            .collect();
        let output = dir.path().join("out.nx");
        let result = write(
            &WriteRequest {
                output: output.to_string_lossy().into_owned(),
                files,
                block_size: Some(4096),
                chunk_size: Some(16384),
            },
            &AtomicBool::new(false),
            &no_report,
        )
        .unwrap();
        assert_eq!(result.files, contents.len() as u64);
        assert_eq!(result.archive_size % 4096, 0);

        let header = read_header(&mut File::open(&output).unwrap(), &output).unwrap();
        assert_eq!(header.chunk_size, 16384);
        assert!(header.blocks.iter().any(|b| b.compression == COPY));
        assert!(header.blocks.iter().any(|b| b.compression == ZSTD));

        let hashes: Vec<String> = contents
            .iter()
            .map(|c| format!("{:016x}", xxhash_rust::xxh3::xxh3_64(c)))
            .collect();
        let bytes = nx::read(
            &nx::ReadRequest {
                archive: output.to_string_lossy().into_owned(),
                hashes,
            },
            &AtomicBool::new(false),
        )
        .unwrap();
        assert_eq!(bytes, contents.concat());
    }

    #[test]
    fn refuses_a_file_that_doesnt_match_its_hash_and_leaves_nothing() {
        let dir = tempfile::tempdir().unwrap();
        for size in [10usize, 50_000] {
            let source = dir.path().join("in");
            std::fs::write(&source, text(size, 1)).unwrap();
            let output = dir.path().join("out.nx");
            let error = write(
                &WriteRequest {
                    output: output.to_string_lossy().into_owned(),
                    files: vec![WriteFile {
                        hash: "0000000000000001".into(),
                        source: source.to_string_lossy().into_owned(),
                        name: "x".into(),
                    }],
                    block_size: Some(4096),
                    chunk_size: Some(16384),
                },
                &AtomicBool::new(false),
                &no_report,
            )
            .unwrap_err();
            assert!(error.to_string().contains("doesn't match"), "{error}");
            assert!(!output.exists());
            assert_eq!(std::fs::read_dir(dir.path()).unwrap().count(), 1);
        }
    }
}
