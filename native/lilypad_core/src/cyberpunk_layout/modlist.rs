//! The archive load order file, `archive/pc/mod/modlist.txt`, as V2077 writes it (`load_order.archive.ts`).
//!
//! The game loads the archives the modlist names first, in its order, then the rest alphabetically. V2077 writes
//! the modlist only when the order differs from the alphabetical one the game uses anyway, one archive file name
//! per line with Windows line endings.

use serde::{Deserialize, Serialize};
use std::cmp::Ordering;

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModListRequest {
    /// Archive file names in load order (the ids of the entries of a Vortex `cyberpunk2077-archive` load order).
    pub archives: Vec<String>,
}

#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ModListResult {
    /// The text of `modlist.txt`, or `None` when the order is the alphabetical one and no modlist is needed.
    pub modlist: Option<String>,
}

/// JavaScript's `<` on strings: UTF-16 code unit order.
fn js_cmp(a: &str, b: &str) -> Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

pub fn modlist(request: &ModListRequest) -> ModListResult {
    let names = &request.archives;
    let alphabetical = names
        .windows(2)
        .all(|pair| js_cmp(&pair[0], &pair[1]) != Ordering::Greater);
    ModListResult {
        modlist: (!alphabetical).then(|| names.join("\r\n")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn run(names: &[&str]) -> Option<String> {
        modlist(&ModListRequest {
            archives: names.iter().map(|n| n.to_string()).collect(),
        })
        .modlist
    }

    #[test]
    fn alphabetical_orders_need_no_modlist() {
        assert_eq!(run(&[]), None);
        assert_eq!(run(&["a.archive", "b.archive", "b.archive"]), None);
        // Upper case sorts before lower case, as in JavaScript.
        assert_eq!(run(&["Z.archive", "a.archive"]), None);
    }

    #[test]
    fn other_orders_are_written_with_windows_line_endings() {
        assert_eq!(
            run(&["b.archive", "a.archive", "c.archive"]).as_deref(),
            Some("b.archive\r\na.archive\r\nc.archive")
        );
        assert_eq!(
            run(&["a.archive", "Z.archive"]).as_deref(),
            Some("a.archive\r\nZ.archive")
        );
    }
}
