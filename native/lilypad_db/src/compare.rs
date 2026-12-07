//! The orderings of MnemonicDB 0.28.2: value comparison per value tag, the four element comparers (E, A, V, T),
//! the five index orderings and the global comparator over whole keys (`GlobalComparer`).
//!
//! C# computes slice bounds and expects the same order, so these must agree with the C# comparers exactly.
//! Where C# would read past a value or throw (a value shorter than its type, invalid UTF-8), this code stays total
//! instead: missing bytes read as zero, and an invalid UTF-8 byte counts as the code point of that byte.

use crate::key::{IndexType, KeyPrefix, ValueTag, PREFIX_SIZE};
use std::cmp::Ordering;

fn read_n<const N: usize>(v: &[u8], at: usize) -> [u8; N] {
    let mut out = [0u8; N];
    if at < v.len() {
        let end = (at + N).min(v.len());
        out[..end - at].copy_from_slice(&v[at..end]);
    }
    out
}

fn u16_at(v: &[u8], at: usize) -> u16 {
    u16::from_le_bytes(read_n(v, at))
}
fn u64_at(v: &[u8], at: usize) -> u64 {
    u64::from_le_bytes(read_n(v, at))
}

/// `float.CompareTo` / `double.CompareTo`: NaN sorts below every number and equals NaN; -0.0 equals 0.0.
fn dotnet_float_cmp(a: f64, b: f64) -> Ordering {
    if a < b {
        Ordering::Less
    } else if a > b {
        Ordering::Greater
    } else if a == b {
        Ordering::Equal
    } else if a.is_nan() {
        if b.is_nan() {
            Ordering::Equal
        } else {
            Ordering::Less
        }
    } else {
        Ordering::Greater
    }
}

fn fold_ascii_lower(b: u8) -> u8 {
    b.to_ascii_lowercase()
}

/// Decodes one UTF-8 code point the way `Utf8Comparer.DecodeUtf8CodePoint` does (no overlong or surrogate checks).
fn decode_code_point(s: &[u8], index: &mut usize) -> u32 {
    let first = s[*index];
    let (mut cp, extra) = if first & 0b1000_0000 == 0 {
        (first as u32, 0)
    } else if first & 0b1110_0000 == 0b1100_0000 {
        ((first & 0b0001_1111) as u32, 1)
    } else if first & 0b1111_0000 == 0b1110_0000 {
        ((first & 0b0000_1111) as u32, 2)
    } else if first & 0b1111_1000 == 0b1111_0000 {
        ((first & 0b0000_0111) as u32, 3)
    } else {
        *index += 1;
        return first as u32;
    };
    if *index + extra >= s.len() {
        *index += 1;
        return first as u32;
    }
    for i in 1..=extra {
        let next = s[*index + i];
        if next & 0b1100_0000 != 0b1000_0000 {
            *index += 1;
            return first as u32;
        }
        cp = (cp << 6) | (next & 0b0011_1111) as u32;
    }
    *index += extra + 1;
    cp
}

/// `Rune.ToUpperInvariant`: the simple (one code point) uppercase mapping. Code points whose full mapping is
/// several characters keep their own value, which matches the simple mapping for nearly all of them.
fn to_upper_invariant(cp: u32) -> u32 {
    match char::from_u32(cp) {
        Some(c) => {
            let mut up = c.to_uppercase();
            match (up.next(), up.next()) {
                (Some(u), None) => u as u32,
                _ => cp,
            }
        }
        None => cp,
    }
}

/// `Utf8Comparer.Utf8CaseInsensitiveCompare`.
pub fn utf8_case_insensitive_cmp(a: &[u8], b: &[u8]) -> Ordering {
    let min = a.len().min(b.len());
    let mut i = 0;
    while i < min {
        let (x, y) = (a[i], b[i]);
        if x < 0x80 && y < 0x80 {
            if x != y {
                let (xl, yl) = (fold_ascii_lower(x), fold_ascii_lower(y));
                if xl != yl {
                    return xl.cmp(&yl);
                }
            }
            i += 1;
            continue;
        }
        break;
    }
    let (mut ia, mut ib) = (i, i);
    while ia < a.len() && ib < b.len() {
        let ca = decode_code_point(a, &mut ia);
        let cb = decode_code_point(b, &mut ib);
        if ca < 128 && cb < 128 {
            let (xl, yl) = (fold_ascii_lower(ca as u8), fold_ascii_lower(cb as u8));
            if xl != yl {
                return xl.cmp(&yl);
            }
        } else {
            let c = to_upper_invariant(ca).cmp(&to_upper_invariant(cb));
            if c != Ordering::Equal {
                return c;
            }
        }
    }
    if ia < a.len() {
        return Ordering::Greater;
    }
    if ib < b.len() {
        return Ordering::Less;
    }
    Ordering::Equal
}

/// Compares two values of the same tag (`ValueTag.Compare`).
pub fn compare_values_same_tag(tag: u8, a: &[u8], b: &[u8]) -> Ordering {
    if a.is_empty() && b.is_empty() {
        return Ordering::Equal;
    }
    let Some(tag) = ValueTag::from_u8(tag) else {
        return a.cmp(b);
    };
    match tag {
        ValueTag::Null => Ordering::Equal,
        ValueTag::UInt8 => read_n::<1>(a, 0)[0].cmp(&read_n::<1>(b, 0)[0]),
        ValueTag::UInt16 => u16_at(a, 0).cmp(&u16_at(b, 0)),
        ValueTag::UInt32 => u32::from_le_bytes(read_n(a, 0)).cmp(&u32::from_le_bytes(read_n(b, 0))),
        ValueTag::UInt64 | ValueTag::Reference | ValueTag::HashedBlob => {
            u64_at(a, 0).cmp(&u64_at(b, 0))
        }
        ValueTag::UInt128 => {
            u128::from_le_bytes(read_n(a, 0)).cmp(&u128::from_le_bytes(read_n(b, 0)))
        }
        ValueTag::Int16 => i16::from_le_bytes(read_n(a, 0)).cmp(&i16::from_le_bytes(read_n(b, 0))),
        ValueTag::Int32 => i32::from_le_bytes(read_n(a, 0)).cmp(&i32::from_le_bytes(read_n(b, 0))),
        ValueTag::Int64 => i64::from_le_bytes(read_n(a, 0)).cmp(&i64::from_le_bytes(read_n(b, 0))),
        ValueTag::Int128 => {
            i128::from_le_bytes(read_n(a, 0)).cmp(&i128::from_le_bytes(read_n(b, 0)))
        }
        ValueTag::Float32 => dotnet_float_cmp(
            f32::from_le_bytes(read_n(a, 0)) as f64,
            f32::from_le_bytes(read_n(b, 0)) as f64,
        ),
        ValueTag::Float64 => dotnet_float_cmp(
            f64::from_le_bytes(read_n(a, 0)),
            f64::from_le_bytes(read_n(b, 0)),
        ),
        ValueTag::Ascii | ValueTag::Utf8 | ValueTag::Blob => a.cmp(b),
        ValueTag::Utf8Insensitive => utf8_case_insensitive_cmp(a, b),
        ValueTag::Tuple2UShortUtf8I => u16_at(a, 0).cmp(&u16_at(b, 0)).then_with(|| {
            utf8_case_insensitive_cmp(a.get(2..).unwrap_or(&[]), b.get(2..).unwrap_or(&[]))
        }),
        ValueTag::Tuple3RefUShortUtf8I => u64_at(a, 0)
            .cmp(&u64_at(b, 0))
            .then_with(|| u16_at(a, 8).cmp(&u16_at(b, 8)))
            .then_with(|| {
                utf8_case_insensitive_cmp(a.get(10..).unwrap_or(&[]), b.get(10..).unwrap_or(&[]))
            }),
    }
}

/// Compares two values with their tags: tag first, then the value (`Serializer.Compare`).
pub fn compare_values(a_tag: u8, a: &[u8], b_tag: u8, b: &[u8]) -> Ordering {
    a_tag
        .cmp(&b_tag)
        .then_with(|| compare_values_same_tag(a_tag, a, b))
}

#[derive(Clone, Copy)]
enum Element {
    E,
    A,
    V,
    T,
}

fn compare_element(el: Element, pa: KeyPrefix, a: &[u8], pb: KeyPrefix, b: &[u8]) -> Ordering {
    match el {
        Element::E => (pa.lower & 0xFFFF_FFFF_FFFF_FF00).cmp(&(pb.lower & 0xFFFF_FFFF_FFFF_FF00)),
        Element::A => pa.a().cmp(&pb.a()),
        Element::T => pa.t().cmp(&pb.t()),
        Element::V => compare_values(
            pa.tag_raw(),
            &a[PREFIX_SIZE..],
            pb.tag_raw(),
            &b[PREFIX_SIZE..],
        ),
    }
}

fn order_of(index: IndexType) -> Option<[Element; 4]> {
    use Element::*;
    Some(match index {
        IndexType::TxLog => [T, E, A, V],
        IndexType::EavtCurrent | IndexType::EavtHistory => [E, A, V, T],
        IndexType::AevtCurrent | IndexType::AevtHistory => [A, E, V, T],
        IndexType::AvetCurrent | IndexType::AvetHistory => [A, V, E, T],
        IndexType::VaetCurrent | IndexType::VaetHistory => [V, A, E, T],
        IndexType::None => return None,
    })
}

/// Compares two whole keys inside one index ordering (the index byte is not compared).
pub fn compare_in_index(index: IndexType, a: &[u8], b: &[u8]) -> Ordering {
    let (pa, pb) = (KeyPrefix::read(a), KeyPrefix::read(b));
    let Some(order) = order_of(index) else {
        return a.cmp(b);
    };
    for el in order {
        let c = compare_element(el, pa, a, pb, b);
        if c != Ordering::Equal {
            return c;
        }
    }
    Ordering::Equal
}

/// `GlobalComparer.Compare`: the index byte first, then the ordering of that index. Keys of an unknown index
/// compare by their bytes so the order stays total.
pub fn global_compare(a: &[u8], b: &[u8]) -> Ordering {
    let (pa, pb) = (KeyPrefix::read(a), KeyPrefix::read(b));
    let c = pa.index_raw().cmp(&pb.index_raw());
    if c != Ordering::Equal {
        return c;
    }
    match IndexType::from_u8(pa.index_raw()) {
        Some(IndexType::None) | None => a.cmp(b),
        Some(index) => compare_in_index(index, a, b),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::key::{make_entity_id, Datom, PARTITION_ENTITY, TX_MIN};

    fn key(index: IndexType, e: u64, a: u16, t: u64, tag: ValueTag, v: &[u8]) -> Vec<u8> {
        Datom::new(KeyPrefix::new(e, a, t, false, tag, index), v.to_vec()).to_key()
    }

    #[test]
    fn case_insensitive_strings() {
        assert_eq!(
            utf8_case_insensitive_cmp(b"Hello", b"hELLO"),
            Ordering::Equal
        );
        assert_eq!(utf8_case_insensitive_cmp(b"abc", b"ABD"), Ordering::Less);
        assert_eq!(utf8_case_insensitive_cmp(b"abc", b"ab"), Ordering::Greater);
        // Letters fold to lower case (0x61..), so '_' (0x5F) sorts before them, as in C#'s FoldAsciiToLower.
        assert_eq!(utf8_case_insensitive_cmp(b"_", b"A"), Ordering::Less);
        assert_eq!(
            utf8_case_insensitive_cmp("Straße".as_bytes(), "STRAẞE".as_bytes()),
            Ordering::Less
        );
        assert_eq!(
            utf8_case_insensitive_cmp("é".as_bytes(), "É".as_bytes()),
            Ordering::Equal
        );
        assert_eq!(
            utf8_case_insensitive_cmp("ä".as_bytes(), "b".as_bytes()),
            Ordering::Greater
        );
    }

    #[test]
    fn numbers_follow_dotnet_rules() {
        let f = |x: f64| x.to_le_bytes().to_vec();
        assert_eq!(
            compare_values_same_tag(ValueTag::Float64 as u8, &f(f64::NAN), &f(-1e300)),
            Ordering::Less
        );
        assert_eq!(
            compare_values_same_tag(ValueTag::Float64 as u8, &f(-0.0), &f(0.0)),
            Ordering::Equal
        );
        assert_eq!(
            compare_values_same_tag(
                ValueTag::Int64 as u8,
                &(-5i64).to_le_bytes(),
                &3i64.to_le_bytes()
            ),
            Ordering::Less
        );
        assert_eq!(
            compare_values_same_tag(
                ValueTag::UInt64 as u8,
                &u64::MAX.to_le_bytes(),
                &3u64.to_le_bytes()
            ),
            Ordering::Greater
        );
    }

    #[test]
    fn hashed_blobs_compare_by_hash_only() {
        let mut a = 7u64.to_le_bytes().to_vec();
        a.extend_from_slice(b"zzz");
        let mut b = 7u64.to_le_bytes().to_vec();
        b.extend_from_slice(b"aaa");
        assert_eq!(
            compare_values_same_tag(ValueTag::HashedBlob as u8, &a, &b),
            Ordering::Equal
        );
    }

    #[test]
    fn index_orderings() {
        let e1 = make_entity_id(PARTITION_ENTITY, 1);
        let e2 = make_entity_id(PARTITION_ENTITY, 2);
        let t1 = TX_MIN + 1;
        let t2 = TX_MIN + 2;
        let one = 1u64.to_le_bytes();
        let two = 2u64.to_le_bytes();
        // EAVT: entity before attribute.
        let a = key(IndexType::EavtCurrent, e1, 9, t2, ValueTag::UInt64, &two);
        let b = key(IndexType::EavtCurrent, e2, 1, t1, ValueTag::UInt64, &one);
        assert_eq!(global_compare(&a, &b), Ordering::Less);
        // AEVT: attribute before entity.
        let a = key(IndexType::AevtCurrent, e1, 9, t1, ValueTag::UInt64, &one);
        let b = key(IndexType::AevtCurrent, e2, 1, t1, ValueTag::UInt64, &one);
        assert_eq!(global_compare(&a, &b), Ordering::Greater);
        // AVET: value before entity.
        let a = key(IndexType::AvetCurrent, e1, 1, t1, ValueTag::UInt64, &two);
        let b = key(IndexType::AvetCurrent, e2, 1, t1, ValueTag::UInt64, &one);
        assert_eq!(global_compare(&a, &b), Ordering::Greater);
        // TxLog: transaction first.
        let a = key(IndexType::TxLog, e2, 1, t1, ValueTag::UInt64, &one);
        let b = key(IndexType::TxLog, e1, 1, t2, ValueTag::UInt64, &one);
        assert_eq!(global_compare(&a, &b), Ordering::Less);
        // The index byte comes before everything else.
        let a = key(IndexType::EavtHistory, e1, 1, t1, ValueTag::UInt64, &one);
        let b = key(IndexType::EavtCurrent, e2, 9, t2, ValueTag::UInt64, &two);
        assert_eq!(global_compare(&a, &b), Ordering::Greater);
        // The retract flag is not part of the order.
        let a = key(IndexType::EavtHistory, e1, 1, t1, ValueTag::UInt64, &one);
        let mut b = a.clone();
        b[8] |= 1;
        assert_eq!(global_compare(&a, &b), Ordering::Equal);
    }
}
