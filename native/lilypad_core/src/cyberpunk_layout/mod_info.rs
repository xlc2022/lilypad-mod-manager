//! The mod name and version V2077 reads from a download's file name (`modInfoFromArchivePath`).

use regex::Regex;
use std::sync::LazyLock;

/// Nexus download file names: `Name 28390 4.9.3 2026-09-28T20-02Z 9ka2kytex`, plus Vortex's copy (`(2)`, `.1`) and
/// `+variant` suffixes.
static NEXUS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"^(?<name>.+?) (?<id>[0-9]+) (?<major>[^.\s]+)(?:\.(?<minor>[^.\s]+)(?:\.(?<patch>\S+))?)? (?<createTime>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}-[0-9]{2}Z) [A-Za-z0-9]+(?<copy>\.[0-9]+|\([0-9]+\))?(?:\+(?<variant>.+))?$",
    )
    .expect("valid regex")
});

/// Older Nexus downloads: `Name-28390-4-9-3-1664414660`.
static LEGACY_NEXUS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"^(?<name>.+?)-(?<id>[0-9]+)-(?<major>[A-Za-z0-9_]+)(?:-(?<minor>[A-Za-z0-9_]+)(?:-(?<patch>[A-Za-z0-9_]+))?)?-(?<createTime>[0-9]+)(?<copy>\.[0-9]+|\([0-9]+\))?(?:\+(?<variant>.+))?$",
    )
    .expect("valid regex")
});

pub struct ModInfo {
    /// The name V2077 uses for folders it creates for the mod (`red4ext\plugins\<name>`, `r6\scripts\<name>`).
    pub name: String,
}

/// The name V2077 gives a mod whose archive name isn't a Nexus download name.
const GENERATED_NAME_TAG: &str = " (V2077)";

/// `archive_name` is the archive's file name; V2077 sees it without its extension (Vortex's install folder).
/// V2077 also reads a version from the name, which only goes into Vortex's mod attributes, so it isn't read here.
pub fn from_archive_name(archive_name: &str) -> ModInfo {
    let cleaned = strip_extension(archive_name);
    match NEXUS
        .captures(cleaned)
        .or_else(|| LEGACY_NEXUS.captures(cleaned))
    {
        Some(c) => ModInfo {
            name: c["name"].to_string(),
        },
        None => ModInfo {
            name: format!("{cleaned}{GENERATED_NAME_TAG}"),
        },
    }
}

fn strip_extension(name: &str) -> &str {
    let name = name.rsplit(['/', '\\']).next().unwrap_or(name);
    match name.rfind('.') {
        Some(i) if i > 0 => &name[..i],
        _ => name,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_both_nexus_file_name_styles() {
        let legacy =
            from_archive_name("Fake Mod For Examples-8279-v1-0a-1664414660+varianttag.zip");
        assert_eq!(legacy.name, "Fake Mod For Examples");
        let current =
            from_archive_name("DigitalVixenCore 28390 4.9.3 2026-09-28T20-02Z 9ka2kytex.7z");
        assert_eq!(current.name, "DigitalVixenCore");
        assert_eq!(from_archive_name("some mod.zip").name, "some mod (V2077)");
    }
}
