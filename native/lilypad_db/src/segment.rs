//! The packed datom layout the .NET side uses (`IndexSegment`), and MnemonicDB's database export format (`MDBX`,
//! `DatomStore.ExportAsync`/`ImportAsync`), which is made of such segments.
//!
//! An index segment of `n` datoms is, all little-endian: `n` upper halves of the prefixes (`u64`), `n` lower halves
//! (`u64`), `n + 1` offsets (`i32`, from the start of the segment) of each value and of the end of the last one, then
//! the values. An empty segment may also be zero bytes long.

use crate::key::{Datom, IndexType, KeyPrefix};
use crate::store::{Error, Result};
use std::io::{Read, Write};

/// Reads `count` datoms from an index segment.
pub fn decode_segment(count: usize, data: &[u8]) -> Result<Vec<Datom>> {
    if count == 0 {
        return Ok(Vec::new());
    }
    let header = count
        .checked_mul(20)
        .and_then(|h| h.checked_add(4))
        .ok_or_else(|| Error::Invalid("index segment too large".into()))?;
    if data.len() < header {
        return Err(Error::Invalid(format!(
            "index segment of {count} datoms is only {} bytes",
            data.len()
        )));
    }
    let u64_at = |i: usize| u64::from_le_bytes(data[i..i + 8].try_into().unwrap());
    let offset_at = |row: usize| {
        let i = count * 16 + row * 4;
        i32::from_le_bytes(data[i..i + 4].try_into().unwrap())
    };
    let mut out = Vec::with_capacity(count);
    for row in 0..count {
        let prefix = KeyPrefix {
            upper: u64_at(row * 8),
            lower: u64_at(count * 8 + row * 8),
        };
        let (from, to) = (offset_at(row), offset_at(row + 1));
        if from < header as i32 || to < from || to as usize > data.len() {
            return Err(Error::Invalid(format!(
                "index segment row {row} has bad value offsets {from}..{to}"
            )));
        }
        out.push(Datom::new(
            prefix,
            data[from as usize..to as usize].to_vec(),
        ));
    }
    Ok(out)
}

/// Writes datoms as an index segment.
pub fn encode_segment(datoms: &[Datom]) -> Vec<u8> {
    let count = datoms.len();
    if count == 0 {
        return Vec::new();
    }
    let header = count * 20 + 4;
    let values: usize = datoms.iter().map(|d| d.value.len()).sum();
    let mut out = Vec::with_capacity(header + values);
    for d in datoms {
        out.extend_from_slice(&d.prefix.upper.to_le_bytes());
    }
    for d in datoms {
        out.extend_from_slice(&d.prefix.lower.to_le_bytes());
    }
    let mut offset = header;
    for d in datoms {
        out.extend_from_slice(&(offset as i32).to_le_bytes());
        offset += d.value.len();
    }
    out.extend_from_slice(&(offset as i32).to_le_bytes());
    for d in datoms {
        out.extend_from_slice(&d.value);
    }
    out
}

const FOUR_CC: &[u8; 4] = b"MDBX";
const EXPORT_VERSION: u16 = 1;
/// Datoms per chunk in an export (`ImportExport.ChunkSize`).
pub const EXPORT_CHUNK: usize = 16 * 1024;

/// Writes the export header.
pub(crate) fn write_export_header(out: &mut impl Write) -> Result<()> {
    out.write_all(FOUR_CC).map_err(io)?;
    out.write_all(&EXPORT_VERSION.to_le_bytes()).map_err(io)?;
    Ok(())
}

/// Writes one chunk of datoms of one index.
pub(crate) fn write_export_chunk(
    out: &mut impl Write,
    index: IndexType,
    datoms: &[Datom],
) -> Result<()> {
    let data = encode_segment(datoms);
    out.write_all(&[index as u8]).map_err(io)?;
    out.write_all(&(datoms.len() as u32).to_le_bytes())
        .map_err(io)?;
    out.write_all(&(data.len() as u32).to_le_bytes())
        .map_err(io)?;
    out.write_all(&data).map_err(io)?;
    Ok(())
}

/// Reads an export: the header, then each chunk until the end, passing every datom (with its index set to the
/// chunk's index) to `sink`.
pub(crate) fn read_export(
    input: &mut impl Read,
    mut sink: impl FnMut(Datom) -> Result<()>,
) -> Result<u64> {
    let mut four_cc = [0u8; 4];
    input
        .read_exact(&mut four_cc)
        .map_err(|_| Error::Invalid("not a database export (too short)".into()))?;
    if &four_cc != FOUR_CC {
        return Err(Error::Invalid("not a database export".into()));
    }
    let mut version = [0u8; 2];
    input.read_exact(&mut version).map_err(io)?;
    if u16::from_le_bytes(version) != EXPORT_VERSION {
        return Err(Error::Invalid(format!(
            "unsupported database export version {}",
            u16::from_le_bytes(version)
        )));
    }
    let mut imported = 0;
    loop {
        let mut index = [0u8; 1];
        if input.read(&mut index).map_err(io)? == 0 {
            break;
        }
        let index = IndexType::from_u8(index[0])
            .filter(|i| *i != IndexType::None)
            .ok_or_else(|| Error::Invalid(format!("bad index {} in export", index[0])))?;
        let mut header = [0u8; 8];
        input.read_exact(&mut header).map_err(io)?;
        let count = u32::from_le_bytes(header[0..4].try_into().unwrap()) as usize;
        let size = u32::from_le_bytes(header[4..8].try_into().unwrap()) as usize;
        let mut data = vec![0u8; size];
        input.read_exact(&mut data).map_err(io)?;
        for d in decode_segment(count, &data)? {
            sink(d.with_index(index))?;
            imported += 1;
        }
    }
    Ok(imported)
}

fn io(e: std::io::Error) -> Error {
    Error::Storage(e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::key::ValueTag;

    #[test]
    fn segment_round_trip() {
        let datoms = vec![
            Datom::new(
                KeyPrefix::new(1, 2, 3, false, ValueTag::Utf8, IndexType::EavtCurrent),
                b"hello".to_vec(),
            ),
            Datom::new(
                KeyPrefix::new(4, 5, 6, true, ValueTag::Null, IndexType::TxLog),
                Vec::new(),
            ),
        ];
        let data = encode_segment(&datoms);
        assert_eq!(data.len(), 2 * 20 + 4 + 5);
        assert_eq!(decode_segment(2, &data).unwrap(), datoms);
        assert!(decode_segment(0, &[]).unwrap().is_empty());
        assert!(decode_segment(2, &data[..10]).is_err());
    }
}
