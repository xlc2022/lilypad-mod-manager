//! Where the files of a Cyberpunk 2077 mod archive go in the game folder, decided the way Vortex's Cyberpunk
//! extension (V2077, <https://github.com/E1337Kat/cyberpunk2077_ext_redux>, GPL-3.0, version 0.13.3) decides it.
//!
//! Most Cyberpunk collections are made with Vortex, and a collection usually lists only which archives to install,
//! not where their files go: every user's Vortex runs V2077's installers again. Lilypad installs those collections
//! the same way by running a port of V2077's installer pipeline here. The port keeps V2077's behaviour, quirks
//! included; the tests run V2077's own example mods (`tests/fixtures/v2077_examples.json`).
//!
//! Where V2077 asks the user (deprecated framework versions, protected config files, layouts it can't place, the
//! fallback installer), this planner goes ahead as if the user had agreed, which is what collection curators tell
//! Vortex users to do, and lists the question in `prompted`. Where V2077 refuses to install, so does this planner.
//!
//! Paths inside the planner are Windows-style (`\`), as in V2077; the request and the result use `/`.

mod installers;
mod mod_info;
pub mod modlist;
pub mod tree;

use serde::{Deserialize, Serialize};
use std::collections::HashMap;

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlanRequest {
    /// The file name of the downloaded mod archive (the mod name is read from it, like Vortex does).
    pub archive_name: String,
    /// Every file in the archive, relative to its root, with `/` or `\` separators. No directories.
    pub files: Vec<String>,
    /// Text contents of the files the planner asked for in an earlier `needContents` result.
    #[serde(default)]
    pub contents: HashMap<String, String>,
}

#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct FileDestination {
    pub source: String,
    pub destination: String,
}

#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum PlanResult {
    /// Where every file of the archive goes, relative to the game folder.
    #[serde(rename_all = "camelCase")]
    Planned {
        installer: String,
        files: Vec<FileDestination>,
        /// The questions Vortex would have asked, answered with "install anyway".
        prompted: Vec<String>,
    },
    /// The planner needs the text of these files (paths as given in the request): call again with `contents`.
    #[serde(rename_all = "camelCase")]
    NeedContents { paths: Vec<String> },
    /// V2077 refuses to install this archive.
    #[serde(rename_all = "camelCase")]
    Refused { installer: String, message: String },
}

pub fn plan(request: &PlanRequest) -> PlanResult {
    installers::plan(request)
}

#[cfg(test)]
mod fixture_tests;
