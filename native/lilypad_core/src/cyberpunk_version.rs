//! Reads Cyberpunk's patch number from the executable's fixed Windows version resource.

use std::path::Path;

use pelite::image::VS_FIXEDFILEINFO_SIGNATURE;
use pelite::pe64::{Pe, PeFile};
use pelite::FileMap;

use crate::fingerprint::ScanError;

pub(crate) fn read(path: &Path) -> Result<String, ScanError> {
    let invalid = |reason: &dyn std::fmt::Display| {
        ScanError::Invalid(format!(
            "cannot read Cyberpunk version from {}: {reason}",
            path.display()
        ))
    };
    let mapped = FileMap::open(path).map_err(|e| invalid(&e))?;
    let image = PeFile::from_bytes(mapped.as_ref()).map_err(|e| invalid(&e))?;
    let resources = image.resources().map_err(|e| invalid(&e))?;
    let info = resources.version_info().map_err(|e| invalid(&e))?;
    let fixed = info
        .fixed()
        .filter(|fixed| fixed.dwSignature == VS_FIXEDFILEINFO_SIGNATURE)
        .ok_or_else(|| invalid(&"invalid fixed version resource"))?;

    // CDPR prints the nonzero patch digit next to the minor digit (2, 5, 1 is 2.51).
    let version = fixed.dwProductVersion;
    let mut label = format!("{}.{}", version.Major, version.Minor);
    if version.Patch != 0 {
        label.push_str(&version.Patch.to_string());
    }
    Ok(label)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_patch_from_the_product_version_not_the_file_build() {
        let fixtures = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures");
        assert_eq!(
            read(&fixtures.join("pe_product_version_250.bin")).unwrap(),
            "2.5"
        );
        assert_eq!(
            read(&fixtures.join("pe_product_version_251.bin")).unwrap(),
            "2.51"
        );
    }

    #[test]
    fn reports_an_unreadable_executable() {
        let file = tempfile::NamedTempFile::new().unwrap();
        assert!(read(file.path()).is_err());
    }
}
