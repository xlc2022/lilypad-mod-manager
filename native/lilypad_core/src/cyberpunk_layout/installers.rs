//! A port of V2077's installer pipeline (`src/installers.ts` and the `installer.*.ts` files it runs).
//!
//! Each installer has a test (does it handle this archive?) and an install (where do the files go?). The first
//! installer whose test passes installs the archive; the order is V2077's. Names, layouts and messages follow
//! V2077 so the two can be compared side by side.

use super::mod_info::{self, ModInfo};
use super::tree::*;
use super::{FileDestination, PlanRequest, PlanResult};
use regex::Regex;
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;

// Installer names, as V2077's `InstallerType` (they appear in results and logs).
const CORE_CET: &str = "Core CET Installer";
const CORE_REDSCRIPT: &str = "Core Redscript Installer";
const CORE_RED4EXT: &str = "Core RED4ext Installer";
const CORE_CSVMERGE: &str = "(DEPRECATED - use TweakXL/ArchiveXL) Core CSVMerge Installer";
const CORE_WOLVENKIT: &str = "Core WolvenKitCLI Installer";
const CORE_AUDIOWARE: &str = "Core Audioware Installer";
const CORE_TWEAKXL: &str = "Core TweakXL Installer";
const CORE_ARCHIVEXL: &str = "Core ArchiveXL Installer";
const CORE_INPUT_LOADER: &str = "Core Input Loader Installer (special case of Red4Ext)";
const CORE_MOD_SETTINGS: &str = "Core Mod Settings Installer (special case of Red4Ext)";
const CORE_CYBERCAT: &str = "CyberCAT Save Editor Installer";
const CORE_AMM: &str = "Core Appearance Menu Mod Installer (special case of CET)";
const CORE_CYBERSCRIPT: &str = "Core CyberScript Installer";
const ASI: &str = "ASI Mod Installer";
const MULTI_TYPE: &str = "MultiType Mod Installer";
const RED4EXT: &str = "RED4ext Mod Installer";
const REDMOD: &str = "REDmod Installer";
const AMM: &str = "AMM Mod Installer";
const CET: &str = "CET Mod Installer";
const REDSCRIPT: &str = "Redscript Mod Installer";
const AUDIOWARE: &str = "Audioware Mod Installer";
const TWEAKXL: &str = "TweakXL Mod Installer";
const INI: &str = "INI Mod Installer";
const CONFIG_JSON: &str = "JSON Config Mod Installer";
const CONFIG_XML: &str = "XML Config Mod Installer";
const PRESET: &str = "Character Preset Installer";
const ARCHIVE: &str = "Archive + ArchiveXL Mod Installer";
const FALLBACK: &str = "Fallback Installer";

// Paths (V2077's `installers.layouts.ts`).
const KNOWN_TOPLEVEL_DIRS: [&str; 6] = ["archive", "bin", "engine", "r6", "red4ext", "mods"];
const EXTRA_FILE_EXTENSIONS: [&str; 11] = [
    ".md", ".txt", ".pdf", ".png", ".jpg", ".webp", ".gif", ".svg", ".odt", ".rtf", ".doc",
];
const MODS_EXTRA_BASEDIR: &str = "V2077\\mod-extra-files\\";

const ARCHIVE_EXT: &str = ".archive";
const XL_EXT: &str = ".xl";
const ARCHIVE_CANON: &str = "archive\\pc\\mod\\";
const ARCHIVE_HERITAGE: &str = "archive\\pc\\patch\\";

const REDSCRIPT_CORE_FILES: [&str; 3] = [
    "engine\\config\\base\\scripts.ini",
    "engine\\tools\\scc.exe",
    "r6\\config\\cybercmd\\scc.toml",
];
const DEPRECATED_REDSCRIPT_CORE_FILES: [&str; 3] = [
    "engine\\config\\base\\scripts.ini",
    "engine\\tools\\scc.exe",
    "r6\\scripts\\redscript.toml",
];

const INPUT_LOADER_CORE: &str = "red4ext\\plugins\\input_loader\\input_loader.dll";
const MOD_SETTINGS_CORE: &str = "red4ext\\plugins\\mod_settings\\mod_settings.dll";
const TWEAK_XL_CORE: &str = "red4ext\\plugins\\TweakXL\\TweakXL.dll";
const TWEAK_XL_PREFIX: &str = "r6\\tweaks\\";
const TWEAK_XL_EXTENSIONS: [&str; 2] = [".yaml", ".yml"];
const AUDIOWARE_CORE: &str = "red4ext\\plugins\\audioware\\audioware.dll";
const AUDIOWARE_PREFIX: &str = "r6\\audioware\\";
const AUDIOWARE_EXTENSIONS: [&str; 6] = [".yaml", ".yml", ".wav", ".ogg", ".mp3", ".flac"];
const ARCHIVE_XL_CORE: &str = "red4ext\\plugins\\ArchiveXL\\ArchiveXL.dll";

const CONFIG_XML_BASEDIR: &str = "r6\\config\\";
const CONFIG_XML_MERGEABLE_BASEDIR: &str = "r6\\input\\";
const CONFIG_XML_PROTECTED_FILES: [&str; 4] = [
    "r6\\config\\inputContexts.xml",
    "r6\\config\\inputDeadzones.xml",
    "r6\\config\\inputUserMappings.xml",
    "r6\\config\\uiInputActions.xml",
];

const CONFIG_JSON_PROTECTED_FILES: [&str; 4] = [
    "engine\\config\\giweights.json",
    "r6\\config\\bumpersSettings.json",
    "r6\\config\\settings\\options.json",
    "r6\\config\\settings\\platform\\pc\\options.json",
];
const CONFIG_JSON_PROTECTED_DIRS: [&str; 4] = [
    "engine\\config\\",
    "r6\\config\\",
    "r6\\config\\settings\\",
    "r6\\config\\settings\\platform\\pc\\",
];
const CONFIG_JSON_FIXABLE: [(&str, &str); 2] = [
    ("giweights.json", "engine\\config\\giweights.json"),
    ("bumpersSettings.json", "r6\\config\\bumpersSettings.json"),
];
const CONFIG_JSON_UNFIXABLE: [&str; 1] = ["options.json"];

const CONFIG_INI_BASEDIR: &str = "engine\\config\\platform\\pc";
const RESHADE_BASEDIR: &str = "bin\\x64";
const RESHADE_SHADER_DIRNAME: &str = "reshade-shaders";

const CET_GLOBAL_INI: &str = "bin\\x64\\global.ini";
const CET_INIT: &str = "init.lua";
const CET_PREFIX: &str = "bin\\x64\\plugins\\cyber_engine_tweaks\\mods";
const CET_CORE: &str = "bin\\x64\\plugins\\cyber_engine_tweaks.asi";

const CYBERSCRIPT_CORE_ASI: &str = "bin\\x64\\plugins\\ImmersiveRoleplayFramework.asi";
const CYBERSCRIPT_CORE_CETBASEDIR: &str = "bin\\x64\\plugins\\cyber_engine_tweaks\\mods\\quest_mod";
const CYBERSCRIPT_CORE_CPSTYLING: &str = "bin\\x64\\plugins\\cyber_engine_tweaks\\mods\\CPStyling";

const RED4EXT_ONE_NINE: [&str; 4] = [
    "bin\\x64\\winmm.dll",
    "red4ext\\LICENSE.txt",
    "red4ext\\THIRD_PARTY_LICENSES.txt",
    "red4ext\\RED4ext.dll",
];
const RED4EXT_ONE_SEVEN: [&str; 4] = [
    "bin\\x64\\d3d11.dll",
    "red4ext\\LICENSE.txt",
    "red4ext\\THIRD_PARTY_LICENSES.txt",
    "red4ext\\RED4ext.dll",
];
const RED4EXT_DEPRECATED: [&str; 3] = [
    "bin\\x64\\powrprof.dll",
    "red4ext\\LICENSE.txt",
    "red4ext\\RED4ext.dll",
];
const RED4EXT_PLUGIN_BASEDIR: &str = "red4ext\\plugins";
const RED4EXT_MOD_BASEDIR: &str = "red4ext\\plugins\\";
const RED4EXT_CORE_DLL: &str = "red4ext\\RED4ext.dll";
const RED4EXT_RESERVED_DLLS: [&str; 9] = [
    "clrcompression.dll",
    "clrjit.dll",
    "coreclr.dll",
    "D3DCompiler_47_cor3.dll",
    "mscordaccore.dll",
    "PenImc_cor3.dll",
    "PresentationNative_cor3.dll",
    "vcruntime140_cor3.dll",
    "wpfgfx_cor3.dll",
];
const RED4EXT_RESERVED_DIRS: [&str; 1] = ["bin\\x64\\"];

const REDS_EXT: &str = ".reds";
const REDS_PREFIX: &str = "r6\\scripts";
const REDS_HINTS_PREFIX: &str = "r6\\config\\redsUserHints";
const REDS_STORAGES_PREFIX: &str = "r6\\storages";

const REDMOD_BASEDIR: &str = "mods";
const REDMOD_INFO: &str = "info.json";
const REDMOD_SUBTYPE_DIRNAMES: [&str; 4] = ["archives", "customSounds", "scripts", "tweaks"];
const REDMOD_SCRIPT_SUBDIRS: [&str; 5] = ["core", "cyberpunk", "exec", "samples", "tests"];
const REDMOD_TWEAK_SUBDIRS: [&str; 2] =
    ["base\\gameplay\\static_data", "ep1\\gameplay\\static_data"];
const REDMOD_MODDED_DIR: &str = "r6\\cache\\modded";

const ASI_EXT: &str = ".asi";
const ASI_PATH: &str = "bin\\x64\\plugins";

const CYBERCAT_BASEDIR: &str = "CyberCAT";
const CYBERCAT_REQUIRED: [&str; 8] = [
    "CP2077SaveEditor.exe",
    "D3DCompiler_47_cor3.dll",
    "e_sqlite3.dll",
    "kraken.dll",
    "PenImc_cor3.dll",
    "PresentationNative_cor3.dll",
    "vcruntime140_cor3.dll",
    "wpfgfx_cor3.dll",
];

const PRESET_EXT: &str = ".preset";
const PRESET_CYBERCAT_BASEDIR: &str = "V2077\\presets\\cybercat\\";
const PRESET_UNLOCKER_BASEDIR: &str =
    "bin\\x64\\plugins\\cyber_engine_tweaks\\mods\\AppearanceChangeUnlocker\\character-presets";
const PRESET_CYBERCAT_REQUIRED_KEYS: [&str; 7] = [
    "DataExists",
    "Unknown1",
    "UnknownFirstBytes",
    "FirstSection",
    "SecondSection",
    "ThirdSection",
    "StringTriples",
];

const AMM_BASEDIR: &str = "bin\\x64\\plugins\\cyber_engine_tweaks\\mods\\AppearanceMenuMod";
const AMM_CUSTOMS_DIRNAME: &str = "Collabs";
const AMM_USERMOD_DIRNAME: &str = "User";

static PRESET_FEM: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"LocKey#14444638123505366956:[0-9]+").unwrap());
static PRESET_MASC: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"LocKey#[0-9]+:[0-9]+").unwrap());

fn amm_lua_kinds() -> &'static [(Vec<Regex>, String)] {
    static KINDS: LazyLock<Vec<(Vec<Regex>, String)>> = LazyLock::new(|| {
        let re = |words: &[&str]| {
            words
                .iter()
                .map(|w| Regex::new(&format!(r"{w}\s*=")).unwrap())
                .collect()
        };
        let dir = |sub: &str| join(&[AMM_BASEDIR, AMM_CUSTOMS_DIRNAME, sub]);
        vec![
            (
                re(&["modder", "unique_identifier", "entity_id", "appearances"]),
                dir("Custom Appearances"),
            ),
            (
                re(&["modder", "unique_identifier", "entity_info"]),
                dir("Custom Entities"),
            ),
            (
                re(&["modder", "category", "entity_path", "anims"]),
                dir("Custom Poses"),
            ),
            (
                re(&["modder", "unique_identifier", "props"]),
                dir("Custom Props"),
            ),
        ]
    });
    &KINDS
}

fn amm_json_kinds() -> Vec<(Vec<&'static str>, String)> {
    let dir = |sub: &str| join(&[AMM_BASEDIR, AMM_USERMOD_DIRNAME, sub]);
    vec![
        (vec!["name", "props", "lights"], dir("Decor")),
        (vec!["x", "y", "z"], dir("Locations")),
        (vec!["title", "actors"], dir("Scripts")),
        (vec!["Text", "Border"], dir("Themes")),
    ]
}

//
// Instructions and layouts
//

#[derive(Debug, Clone)]
enum Instruction {
    Copy(String, String),
    /// A directory V2077 creates; Lilypad's loadouts hold files only, so it is counted but not returned.
    Mkdir(String),
    /// Vortex mod metadata; counted, not returned.
    Attribute,
}

impl Instruction {
    fn destination(&self) -> Option<&str> {
        match self {
            Instruction::Copy(_, d) | Instruction::Mkdir(d) => Some(d),
            Instruction::Attribute => None,
        }
    }
}

/// V2077's `instructionsForSourceToDestPairs`: directories are dropped.
fn pairs(pairs: impl IntoIterator<Item = (String, String)>) -> Vec<Instruction> {
    pairs
        .into_iter()
        .filter(|(s, _)| !s.ends_with(SEP))
        .map(|(s, d)| Instruction::Copy(s, d))
        .collect()
}

fn same(files: impl IntoIterator<Item = String>) -> Vec<Instruction> {
    pairs(files.into_iter().map(|f| (f.clone(), f)))
}

fn mkdirs(dirs: &[&str]) -> Vec<Instruction> {
    dirs.iter()
        .map(|d| Instruction::Mkdir(normalize(d)))
        .collect()
}

enum Maybe {
    Match(&'static str, Vec<Instruction>),
    NoMatch,
    Conflict,
}

impl Maybe {
    fn instructions_or_empty(self) -> Vec<Instruction> {
        match self {
            Maybe::Match(_, i) => i,
            _ => Vec::new(),
        }
    }
}

enum Stop {
    /// V2077 rejects the install with this message.
    Refused(String),
    /// File contents are needed first.
    NeedContents,
}

type Step<T> = Result<T, Stop>;

fn refuse<T>(message: impl Into<String>) -> Step<T> {
    Err(Stop::Refused(message.into()))
}

struct Ctx<'a> {
    tree: FileTree,
    info: ModInfo,
    /// The top directory V2077 removed from a "giftwrapped" archive, if any.
    wrapper: Option<String>,
    contents: &'a HashMap<String, String>,
    missing: RefCell<Vec<String>>,
    prompted: RefCell<Vec<String>>,
}

impl Ctx<'_> {
    fn original_path(&self, path: &str) -> String {
        match &self.wrapper {
            Some(w) => join(&[w, path]),
            None => path.to_string(),
        }
    }

    /// The text of these files (paths in the planner's tree), or `NeedContents` naming every one not supplied yet.
    fn read_all(&self, paths: &[String]) -> Step<Vec<String>> {
        let mut texts = Vec::new();
        let mut missing = false;
        for p in paths {
            match self.contents.get(&self.original_path(p)) {
                Some(text) => texts.push(text.clone()),
                None => {
                    missing = true;
                    self.missing.borrow_mut().push(self.original_path(p));
                }
            }
        }
        if missing {
            Err(Stop::NeedContents)
        } else {
            Ok(texts)
        }
    }

    fn prompt(&self, question: String) {
        self.prompted.borrow_mut().push(question);
    }

    /// V2077's `promptToFallbackOrFailOnUnresolvableLayout`, answered with "install anyway".
    fn unresolvable(&self, installer: &str) -> Vec<Instruction> {
        self.prompt(format!(
            "{installer}: can't figure out how to install this mod, installed as it is"
        ));
        fallback_layout(&self.tree)
    }
}

fn fallback_layout(tree: &FileTree) -> Vec<Instruction> {
    same(tree.all_files_under(ROOT))
}

fn ext_is(p: &str, ext: &str) -> bool {
    extname(p) == ext
}

fn ext_in(p: &str, exts: &[&str]) -> bool {
    exts.contains(&extname(p).as_str())
}

//
// The pipeline
//

type Test = fn(&Ctx) -> Step<bool>;
type Install = fn(&Ctx) -> Step<Vec<Instruction>>;

const PIPELINE: [(&str, Test, Install); 28] = [
    (CORE_CET, test_core_cet, install_all_same),
    (CORE_REDSCRIPT, test_core_redscript, install_core_redscript),
    (CORE_RED4EXT, test_core_red4ext, install_core_red4ext),
    (CORE_CSVMERGE, test_core_csvmerge, install_never),
    (CORE_WOLVENKIT, test_core_wolvenkit, install_never),
    (
        CORE_AUDIOWARE,
        |c| Ok(c.tree.path_in_tree(AUDIOWARE_CORE)),
        |c| Ok(with_dirs(c, &[AUDIOWARE_PREFIX])),
    ),
    (
        CORE_TWEAKXL,
        |c| Ok(c.tree.path_in_tree(TWEAK_XL_CORE)),
        |c| Ok(with_dirs(c, &[TWEAK_XL_PREFIX])),
    ),
    (
        CORE_ARCHIVEXL,
        |c| Ok(c.tree.path_in_tree(ARCHIVE_XL_CORE)),
        install_all_same,
    ),
    (
        CORE_INPUT_LOADER,
        |c| Ok(c.tree.path_in_tree(INPUT_LOADER_CORE)),
        |c| Ok(with_dirs(c, &[CONFIG_XML_MERGEABLE_BASEDIR])),
    ),
    (
        CORE_MOD_SETTINGS,
        |c| Ok(c.tree.path_in_tree(MOD_SETTINGS_CORE)),
        install_all_same,
    ),
    (CORE_CYBERCAT, test_core_cybercat, install_core_cybercat),
    (
        CORE_AMM,
        |c| Ok(c.tree.path_in_tree(&join(&[AMM_BASEDIR, CET_INIT]))),
        install_all_same,
    ),
    (
        CORE_CYBERSCRIPT,
        test_core_cyberscript,
        install_core_cyberscript,
    ),
    (
        ASI,
        |c| {
            Ok(!c
                .tree
                .files_in(ASI_PATH, &|p| ext_is(p, ASI_EXT))
                .is_empty())
        },
        install_asi,
    ),
    (MULTI_TYPE, test_multitype, install_multitype),
    (RED4EXT, test_red4ext, install_red4ext),
    (REDMOD, |c| Ok(detect_redmod(&c.tree)), install_redmod),
    (AMM, test_amm, install_amm),
    (
        CET,
        |c| Ok(detect_cet_canon(&c.tree)),
        |c| Ok(same(c.tree.all_files_under(CET_PREFIX))),
    ),
    (
        REDSCRIPT,
        |c| Ok(detect_redscript(&c.tree)),
        install_redscript,
    ),
    (
        AUDIOWARE,
        |c| Ok(c.tree.path_in_tree(AUDIOWARE_PREFIX)),
        install_audioware,
    ),
    (
        TWEAKXL,
        |c| Ok(c.tree.path_in_tree(TWEAK_XL_PREFIX)),
        install_tweakxl,
    ),
    (INI, test_ini, install_ini),
    (CONFIG_JSON, test_config_json, install_config_json),
    (CONFIG_XML, test_config_xml, install_config_xml),
    (
        PRESET,
        |c| Ok(c.tree.dir_with_some_under(ROOT, &|p| ext_is(p, PRESET_EXT))),
        install_preset,
    ),
    (ARCHIVE, test_archive, install_archive),
    (FALLBACK, |_| Ok(true), install_fallback),
];

fn with_slashes(p: &str) -> String {
    p.replace('\\', "/")
}

/// Every directory above every file, with a trailing separator, as in the file lists Vortex hands installers.
fn with_directories(files: &[String]) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut all = Vec::new();
    for file in files {
        let parts: Vec<&str> = file.split(SEP).collect();
        for i in 1..parts.len() {
            let dir = format!("{}\\", parts[..i].join("\\"));
            if seen.insert(dir.clone()) {
                all.push(dir);
            }
        }
        all.push(file.clone());
    }
    all
}

/// V2077's `detectGiftwrapLayout`: one top directory holding a known game directory is unwrapped.
fn giftwrap_dir(tree: &FileTree) -> Option<String> {
    let top = tree.subdirs_in(ROOT);
    if top.len() != 1 {
        return None;
    }
    let wrapper = top[0].clone();
    tree.subdir_names_in(&wrapper)
        .iter()
        .any(|d| path_in(&KNOWN_TOPLEVEL_DIRS, d))
        .then_some(wrapper)
}

pub fn plan(request: &PlanRequest) -> PlanResult {
    let files: Vec<String> = request.files.iter().map(|f| f.replace('/', "\\")).collect();
    let contents: HashMap<String, String> = request
        .contents
        .iter()
        .map(|(k, v)| (k.replace('/', "\\"), v.clone()))
        .collect();

    let full = FileTree::from_paths(&with_directories(&files));
    let wrapper = giftwrap_dir(&full);
    let tree = match &wrapper {
        Some(w) => full.subtree_from(w),
        None => full,
    };
    let ctx = Ctx {
        tree,
        info: mod_info::from_archive_name(&request.archive_name),
        wrapper,
        contents: &contents,
        missing: RefCell::new(Vec::new()),
        prompted: RefCell::new(Vec::new()),
    };

    let mut installer = FALLBACK;
    let outcome = (|| -> Step<Vec<Instruction>> {
        for (name, test, install) in PIPELINE {
            if test(&ctx)? {
                installer = name;
                return install(&ctx);
            }
        }
        unreachable!("the fallback installer accepts every archive")
    })();

    let instructions = match outcome {
        Ok(i) => i,
        Err(Stop::Refused(message)) => {
            return PlanResult::Refused {
                installer: installer.to_string(),
                message,
            }
        }
        Err(Stop::NeedContents) => {
            let mut paths: Vec<String> = ctx
                .missing
                .borrow()
                .iter()
                .map(|p| with_slashes(p))
                .collect();
            paths.dedup();
            return PlanResult::NeedContents { paths };
        }
    };

    // V2077's `wrapInstall`: files no layout placed get the extra-files layout, then the whole archive falls back.
    let file_count = ctx.tree.file_count();
    let extras = if instructions.len() >= file_count {
        Vec::new()
    } else {
        extra_files(&ctx)
    };
    let mut all = instructions;
    all.extend(extras);
    if all.len() < file_count {
        ctx.prompt(format!(
            "{installer}: some files had no place, so the whole mod was installed as it is"
        ));
        installer = FALLBACK;
        all = fallback_layout(&ctx.tree);
    }

    let mut seen = HashSet::new();
    let files = all
        .into_iter()
        .filter_map(|i| match i {
            Instruction::Copy(s, d) => Some((ctx.original_path(&s), d)),
            _ => None,
        })
        .filter(|pair| seen.insert(pair.clone()))
        .map(|(s, d)| FileDestination {
            source: with_slashes(&s),
            destination: with_slashes(&d),
        })
        .collect();
    let prompted = ctx.prompted.take();
    PlanResult::Planned {
        installer: installer.to_string(),
        files,
        prompted,
    }
}

fn extra_files(ctx: &Ctx) -> Vec<Instruction> {
    let known_toplevel =
        |p: &str| KNOWN_TOPLEVEL_DIRS.contains(&p.split(SEP).next().unwrap_or_default());
    let found = ctx
        .tree
        .pruned(&known_toplevel)
        .files_under(ROOT, &|p| ext_in(p, &EXTRA_FILE_EXTENSIONS));
    let dir = normalize(&format!(".\\{MODS_EXTRA_BASEDIR}\\{}", ctx.info.name));
    pairs(found.iter().map(|f| move_from_to(ROOT, &dir, f)))
}

fn install_all_same(ctx: &Ctx) -> Step<Vec<Instruction>> {
    Ok(same(ctx.tree.source_paths()))
}

fn with_dirs(ctx: &Ctx, dirs: &[&str]) -> Vec<Instruction> {
    let mut i = same(ctx.tree.source_paths());
    i.extend(mkdirs(dirs));
    i
}

fn install_never(_: &Ctx) -> Step<Vec<Instruction>> {
    unreachable!("the test of this installer refuses every archive it matches")
}

fn install_fallback(ctx: &Ctx) -> Step<Vec<Instruction>> {
    ctx.prompt(format!(
        "{FALLBACK}: no installer recognised this mod, installed as it is"
    ));
    Ok(fallback_layout(&ctx.tree))
}

//
// Core frameworks
//

fn test_core_cet(ctx: &Ctx) -> Step<bool> {
    Ok(ctx.tree.source_paths().iter().any(|p| p == CET_CORE))
}

fn all_in_tree(tree: &FileTree, files: &[&str]) -> bool {
    files.iter().all(|f| tree.path_in_tree(f))
}

fn test_core_redscript(ctx: &Ctx) -> Step<bool> {
    Ok(all_in_tree(&ctx.tree, &REDSCRIPT_CORE_FILES)
        || all_in_tree(&ctx.tree, &DEPRECATED_REDSCRIPT_CORE_FILES))
}

fn install_core_redscript(ctx: &Ctx) -> Step<Vec<Instruction>> {
    if !all_in_tree(&ctx.tree, &REDSCRIPT_CORE_FILES) {
        ctx.prompt(format!(
            "{CORE_REDSCRIPT}: this is an old version of redscript"
        ));
    }
    Ok(same(ctx.tree.all_files_under(ROOT)))
}

fn test_core_red4ext(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    Ok(all_in_tree(t, &RED4EXT_ONE_NINE)
        || all_in_tree(t, &RED4EXT_ONE_SEVEN)
        || all_in_tree(t, &RED4EXT_DEPRECATED))
}

fn install_core_red4ext(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let deprecated_only = !all_in_tree(t, &RED4EXT_ONE_NINE) && !all_in_tree(t, &RED4EXT_ONE_SEVEN);
    let mut i = same(t.all_files_under(ROOT));
    if deprecated_only {
        let destinations: Vec<String> = i
            .iter()
            .filter_map(|x| x.destination().map(String::from))
            .collect();
        let new_tree = FileTree::from_paths(&destinations);
        let under = new_tree.all_files_under(ROOT);
        if RED4EXT_DEPRECATED
            .iter()
            .all(|f| under.iter().any(|u| u == f))
        {
            ctx.prompt(format!("{CORE_RED4EXT}: this is an old version of RED4ext"));
        }
    }
    i.extend(mkdirs(&[RED4EXT_PLUGIN_BASEDIR]));
    Ok(i)
}

fn test_core_csvmerge(ctx: &Ctx) -> Step<bool> {
    if ctx
        .tree
        .source_paths()
        .iter()
        .any(|p| p == "csvmerge\\CSVMerge.cmd")
    {
        return refuse("CSVMerge has been deprecated.");
    }
    Ok(false)
}

fn test_core_wolvenkit(ctx: &Ctx) -> Step<bool> {
    let files = ctx.tree.source_paths();
    if files
        .iter()
        .any(|f| f.to_lowercase().starts_with("wolvenkit desktop"))
    {
        return refuse("WolvenKit Desktop is not able to be installed with Vortex.");
    }
    if files
        .iter()
        .any(|f| f == "WolvenKit CLI\\WolvenKit.CLI.exe")
    {
        return refuse("WolvenKit installation has been deprecated.");
    }
    Ok(false)
}

fn test_core_cybercat(ctx: &Ctx) -> Step<bool> {
    Ok(CYBERCAT_REQUIRED.iter().any(|f| ctx.tree.path_in_tree(f)))
}

fn install_core_cybercat(ctx: &Ctx) -> Step<Vec<Instruction>> {
    if !all_in_tree(&ctx.tree, &CYBERCAT_REQUIRED) {
        return refuse("CyberCAT archive seems to be missing required files!");
    }
    Ok(pairs(
        ctx.tree
            .source_paths()
            .iter()
            .map(|f| move_from_to(ROOT, CYBERCAT_BASEDIR, f)),
    ))
}

fn test_core_cyberscript(ctx: &Ctx) -> Step<bool> {
    Ok(cyberscript_required()
        .iter()
        .any(|f| ctx.tree.path_in_tree(f)))
}

fn cyberscript_required() -> [String; 2] {
    [
        CYBERSCRIPT_CORE_ASI.to_string(),
        join(&[CYBERSCRIPT_CORE_CETBASEDIR, CET_INIT]),
    ]
}

fn install_core_cyberscript(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let mut files = vec![CYBERSCRIPT_CORE_ASI.to_string()];
    files.extend(ctx.tree.all_files_under(CYBERSCRIPT_CORE_CETBASEDIR));
    files.extend(ctx.tree.all_files_under(CYBERSCRIPT_CORE_CPSTYLING));
    let missing_required = !cyberscript_required()
        .iter()
        .all(|f| ctx.tree.path_in_tree(f));
    if missing_required {
        return refuse("Didn't find all required CyberScript files!");
    }
    if files.len() != ctx.tree.file_count() {
        return refuse("Found files outside known CyberScript directories!");
    }
    Ok(same(files))
}

//
// ASI
//

fn install_asi(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let instructions = same(ctx.tree.all_files_under(ASI_PATH));
    if instructions.len() != ctx.tree.file_count() {
        return refuse(format!("Too many files in ASI Mod! {}", instructions.len()));
    }
    Ok(instructions)
}

//
// CET
//

fn detect_cet_canon(tree: &FileTree) -> bool {
    !tree
        .find_direct_subdirs_with_some(CET_PREFIX, &|p| basename(p) == CET_INIT)
        .is_empty()
}

fn cet_lazy_layout(tree: &FileTree) -> Maybe {
    let files = tree.all_files_under(CET_PREFIX);
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("cet canon", same(files))
}

//
// RED4ext
//

fn is_dll(p: &str) -> bool {
    ext_is(p, ".dll")
}

fn detect_red4ext_basedir(tree: &FileTree) -> bool {
    tree.dir_with_some_in(RED4EXT_MOD_BASEDIR, &is_dll)
}

fn detect_red4ext_canon_only(tree: &FileTree) -> bool {
    !detect_red4ext_basedir(tree)
        && !tree
            .find_direct_subdirs_with_some(RED4EXT_MOD_BASEDIR, &is_dll)
            .is_empty()
}

fn red4ext_basedir_layout(tree: &FileTree, mod_name: &str) -> Maybe {
    if !detect_red4ext_basedir(tree) {
        return Maybe::NoMatch;
    }
    let to = join(&[RED4EXT_MOD_BASEDIR, mod_name, "\\"]);
    Maybe::Match(
        "red4ext basedir",
        pairs(
            tree.all_files_under(RED4EXT_MOD_BASEDIR)
                .iter()
                .map(|f| move_from_to(RED4EXT_MOD_BASEDIR, &to, f)),
        ),
    )
}

fn red4ext_canon_layout(tree: &FileTree) -> Maybe {
    if !detect_red4ext_canon_only(tree) || detect_red4ext_basedir(tree) {
        return Maybe::NoMatch;
    }
    Maybe::Match(
        "red4ext canon",
        same(tree.all_files_under(RED4EXT_MOD_BASEDIR)),
    )
}

fn red4ext_toplevel_layout(tree: &FileTree, mod_name: &str) -> Maybe {
    if tree.files_in(ROOT, &is_dll).is_empty() {
        return Maybe::NoMatch;
    }
    let to = join(&[RED4EXT_MOD_BASEDIR, mod_name]);
    Maybe::Match(
        "red4ext toplevel",
        pairs(
            tree.all_files_under(ROOT)
                .iter()
                .map(|f| move_from_to(ROOT, &to, f)),
        ),
    )
}

fn red4ext_modnamed_layout(tree: &FileTree) -> Maybe {
    let dirs = tree.find_direct_subdirs_with_some(ROOT, &is_dll);
    match dirs.len() {
        0 => Maybe::NoMatch,
        1 => Maybe::Match(
            "red4ext modnamed",
            pairs(
                tree.all_files_under(&dirs[0])
                    .iter()
                    .map(|f| move_from_to(ROOT, RED4EXT_MOD_BASEDIR, f)),
            ),
        ),
        _ => Maybe::Conflict,
    }
}

fn test_red4ext(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    let dll_dirs = t.find_all_subdirs_with_some(ROOT, &is_dll);
    let toplevel_dlls = t.files_in(ROOT, &is_dll);
    if t.path_in_tree(RED4EXT_CORE_DLL) || (dll_dirs.is_empty() && toplevel_dlls.is_empty()) {
        return Ok(false);
    }
    let reserved_dir = |d: &String| RED4EXT_RESERVED_DIRS.contains(&join(&[d, "\\"]).as_str());
    let reserved_name = |f: &String| RED4EXT_RESERVED_DLLS.contains(&normalize(f).as_str());
    if dll_dirs.iter().any(reserved_dir) || toplevel_dlls.iter().any(reserved_name) {
        return refuse("Red4Ext Mod Installation Canceled, Dangerous DLL paths!");
    }
    Ok(true)
}

fn install_red4ext(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let name = &ctx.info.name;
    let layouts: [&dyn Fn() -> Maybe; 4] = [
        &|| red4ext_basedir_layout(t, name),
        &|| red4ext_canon_layout(t),
        &|| red4ext_toplevel_layout(t, name),
        &|| red4ext_modnamed_layout(t),
    ];
    match first_match(&layouts) {
        Maybe::Match(_, i) => Ok(i),
        Maybe::NoMatch => refuse("Red4Ext installer failed to generate any instructions!"),
        Maybe::Conflict => Ok(ctx.unresolvable(RED4EXT)),
    }
}

/// V2077's `useFirstMatchingLayoutForInstructions`: the first layout that doesn't answer "no match" (a conflict
/// stops the search too).
fn first_match(layouts: &[&dyn Fn() -> Maybe]) -> Maybe {
    for layout in layouts {
        let result = layout();
        if !matches!(result, Maybe::NoMatch) {
            return result;
        }
    }
    Maybe::NoMatch
}

//
// Redscript
//

fn is_reds(p: &str) -> bool {
    path_eq(REDS_EXT, &extname(p))
}

fn redscript_side_files(tree: &FileTree) -> Vec<String> {
    let mut files = tree.files_in(REDS_HINTS_PREFIX, &|p| path_in(&[".toml"], &extname(p)));
    files.extend(tree.all_files_under(REDS_STORAGES_PREFIX));
    files
}

fn detect_redscript_config_only(tree: &FileTree) -> bool {
    !redscript_side_files(tree).is_empty()
}

fn redscript_canon_dirs(tree: &FileTree) -> Vec<String> {
    tree.find_topmost_subdirs_with_some(REDS_PREFIX, &is_reds)
}

fn detect_redscript_basedir(tree: &FileTree) -> bool {
    tree.dir_with_some_in(REDS_PREFIX, &is_reds)
}

fn detect_redscript_canon_only(tree: &FileTree) -> bool {
    !detect_redscript_basedir(tree) && !redscript_canon_dirs(tree).is_empty()
}

fn detect_redscript_toplevel(tree: &FileTree) -> bool {
    !detect_redscript_basedir(tree)
        && !detect_redscript_canon_only(tree)
        && tree.dir_with_some_in(ROOT, &is_reds)
}

fn detect_redscript(tree: &FileTree) -> bool {
    (detect_redscript_config_only(tree) || tree.dir_with_some_under(ROOT, &is_reds))
        && !detect_red4ext_canon_only(tree)
}

fn redscript_basedir_layout(tree: &FileTree, mod_name: &str) -> Maybe {
    if !detect_redscript_basedir(tree) {
        return Maybe::NoMatch;
    }
    let to = join(&[REDS_PREFIX, mod_name]);
    let mut i = pairs(
        tree.all_files_under(REDS_PREFIX)
            .iter()
            .map(|f| move_from_to(REDS_PREFIX, &to, f)),
    );
    i.extend(same(redscript_side_files(tree)));
    Maybe::Match("redscript basedir", i)
}

fn redscript_toplevel_layout(tree: &FileTree, mod_name: &str) -> Maybe {
    if !detect_redscript_toplevel(tree) {
        return Maybe::NoMatch;
    }
    let side = redscript_side_files(tree);
    let to = join(&[REDS_PREFIX, mod_name]);
    let toplevel: Vec<String> = tree
        .all_files_under(ROOT)
        .into_iter()
        .filter(|f| !side.contains(f))
        .collect();
    let mut i = pairs(toplevel.iter().map(|f| move_from_to(ROOT, &to, f)));
    i.extend(same(side));
    Maybe::Match("redscript toplevel", i)
}

fn redscript_canon_layout(tree: &FileTree) -> Maybe {
    let files: Vec<String> = redscript_canon_dirs(tree)
        .iter()
        .flat_map(|d| tree.all_files_under(d))
        .collect();
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    let mut i = same(files);
    i.extend(same(redscript_side_files(tree)));
    Maybe::Match("redscript canon", i)
}

fn redscript_config_only_layout(tree: &FileTree) -> Maybe {
    if !detect_redscript_config_only(tree) {
        return Maybe::NoMatch;
    }
    Maybe::Match("redscript config", same(redscript_side_files(tree)))
}

fn install_redscript(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let name = &ctx.info.name;
    let layouts: [&dyn Fn() -> Maybe; 4] = [
        &|| redscript_basedir_layout(t, name),
        &|| redscript_canon_layout(t),
        &|| redscript_toplevel_layout(t, name),
        &|| redscript_config_only_layout(t),
    ];
    match first_match(&layouts) {
        Maybe::Match(_, i) => Ok(i),
        _ => Ok(ctx.unresolvable(REDSCRIPT)),
    }
}

fn detect_allowed_redscript(tree: &FileTree) -> bool {
    detect_redscript_basedir(tree)
        || detect_redscript_canon_only(tree)
        || detect_redscript_config_only(tree)
}

fn redscript_allowed_in_multi(tree: &FileTree, mod_name: &str) -> Vec<Instruction> {
    let layouts: [&dyn Fn() -> Maybe; 3] = [
        &|| redscript_basedir_layout(tree, mod_name),
        &|| redscript_canon_layout(tree),
        &|| redscript_config_only_layout(tree),
    ];
    first_match(&layouts).instructions_or_empty()
}

//
// TweakXL, Audioware
//

fn tweakxl_layout(tree: &FileTree) -> Maybe {
    let files = tree.files_under(TWEAK_XL_PREFIX, &|p| ext_in(p, &TWEAK_XL_EXTENSIONS));
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("tweakxl", same(files))
}

fn install_tweakxl(ctx: &Ctx) -> Step<Vec<Instruction>> {
    match tweakxl_layout(&ctx.tree) {
        Maybe::Match(_, i) => Ok(i),
        _ => Ok(ctx.unresolvable(TWEAKXL)),
    }
}

fn audioware_layout(tree: &FileTree) -> Maybe {
    let files = tree.files_under(AUDIOWARE_PREFIX, &|p| ext_in(p, &AUDIOWARE_EXTENSIONS));
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("audioware", same(files))
}

fn install_audioware(ctx: &Ctx) -> Step<Vec<Instruction>> {
    match audioware_layout(&ctx.tree) {
        Maybe::Match(_, i) => Ok(i),
        _ => Ok(ctx.unresolvable(AUDIOWARE)),
    }
}

//
// Archives
//

fn is_archive(p: &str) -> bool {
    ext_is(p, ARCHIVE_EXT)
}

fn is_xl(p: &str) -> bool {
    ext_is(p, XL_EXT)
}

fn is_archive_or_xl(p: &str) -> bool {
    is_archive(p) || is_xl(p)
}

fn non_redmod_archives(tree: &FileTree) -> usize {
    tree.files_under(ROOT, &is_archive_or_xl)
        .iter()
        .filter(|p| !path_starts_with(REDMOD_BASEDIR, p))
        .count()
}

fn detect_canon_archives_allowed_externally(tree: &FileTree) -> bool {
    !tree.files_in(ARCHIVE_CANON, &is_xl).is_empty()
        || !tree.files_in(ARCHIVE_CANON, &is_archive).is_empty()
        || !tree.files_in(ARCHIVE_HERITAGE, &is_archive).is_empty()
}

fn archive_xl_layout(tree: &FileTree) -> Maybe {
    let xl = tree.files_in(ARCHIVE_CANON, &is_xl);
    if xl.is_empty() {
        return Maybe::NoMatch;
    }
    let mut i = same(xl);
    i.extend(same(tree.files_in(ARCHIVE_CANON, &is_archive)));
    i.extend(same(
        tree.files_in(ARCHIVE_CANON, &|p| !is_archive_or_xl(p)),
    ));
    if non_redmod_archives(tree) != i.len() {
        return Maybe::Conflict;
    }
    Maybe::Match("archive xl", i)
}

fn archive_canon_layout(tree: &FileTree) -> Maybe {
    let canon = tree.files_in(ARCHIVE_CANON, &is_archive);
    if canon.is_empty() {
        return Maybe::NoMatch;
    }
    if non_redmod_archives(tree) != canon.len() {
        return Maybe::Conflict;
    }
    Maybe::Match("archive canon", same(tree.all_files_under(ARCHIVE_CANON)))
}

fn archive_heritage_layout(tree: &FileTree) -> Maybe {
    if tree.files_in(ARCHIVE_HERITAGE, &is_archive).is_empty() {
        return Maybe::NoMatch;
    }
    let from = normalize(ARCHIVE_HERITAGE);
    let to = normalize(ARCHIVE_CANON);
    Maybe::Match(
        "archive heritage",
        pairs(tree.all_files_under(ARCHIVE_HERITAGE).into_iter().map(|f| {
            let d = f.replacen(&from, &to, 1);
            (f, d)
        })),
    )
}

/// The layout V2077 calls `ArchiveLayout.Other`; its kind matters for no decision here.
fn archive_other_layout(tree: &FileTree) -> Maybe {
    let files: Vec<String> = tree
        .find_all_subdirs_with_some(ROOT, &is_archive_or_xl)
        .iter()
        .flat_map(|d| tree.all_files_under(d))
        .collect();
    Maybe::Match(
        "archive other",
        pairs(files.into_iter().map(|f| {
            let d = if f.starts_with(ARCHIVE_CANON) {
                f.clone()
            } else {
                join(&[ARCHIVE_CANON, &f])
            };
            (f, d)
        })),
    )
}

/// V2077's `instructionsForCanonicalAllowedInMultiType` (also `extraCanonArchiveInstructions`).
fn archive_canon_allowed_in_multi(tree: &FileTree) -> Vec<Instruction> {
    let layouts: [&dyn Fn() -> Maybe; 3] = [
        &|| archive_xl_layout(tree),
        &|| archive_canon_layout(tree),
        &|| archive_heritage_layout(tree),
    ];
    first_match(&layouts).instructions_or_empty()
}

/// V2077's `extraToplevelArchiveInstructions`.
fn archive_toplevel_extras(tree: &FileTree) -> Vec<Instruction> {
    pairs(
        tree.files_in(ROOT, &is_archive_or_xl)
            .iter()
            .map(|f| move_from_to(ROOT, ARCHIVE_CANON, f)),
    )
}

fn test_archive(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    if !t.files_in(ARCHIVE_CANON, &is_xl).is_empty() {
        return Ok(true);
    }
    let files = t.source_paths();
    let archives: Vec<&String> = files
        .iter()
        .filter(|f| extname(f).to_lowercase() == ARCHIVE_EXT)
        .collect();
    if archives.is_empty() {
        return Ok(false);
    }
    if files.len() > archives.len() {
        let important = ["bin", "r6", "red4ext"];
        let has_non_archive = files
            .iter()
            .filter(|f| !archives.contains(f))
            .any(|f| important.contains(&dirname(f).split(SEP).next().unwrap_or_default()));
        return Ok(!has_non_archive);
    }
    Ok(true)
}

fn install_archive(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let layouts: [&dyn Fn() -> Maybe; 4] = [
        &|| archive_xl_layout(t),
        &|| archive_canon_layout(t),
        &|| archive_heritage_layout(t),
        &|| archive_other_layout(t),
    ];
    match first_match(&layouts) {
        Maybe::Match(_, i) => Ok(i),
        Maybe::NoMatch => refuse(format!(
            "{ARCHIVE} installer failed to generate any instructions!"
        )),
        Maybe::Conflict => Ok(ctx.unresolvable(ARCHIVE)),
    }
}

//
// Config files: XML, JSON, INI
//

fn is_xml(p: &str) -> bool {
    ext_is(p, ".xml")
}

fn xml_protected(tree: &FileTree) -> Vec<String> {
    let names: Vec<String> = CONFIG_XML_PROTECTED_FILES
        .iter()
        .map(|f| basename(f))
        .collect();
    tree.files_in(CONFIG_XML_BASEDIR, &is_xml)
        .into_iter()
        .filter(|x| names.contains(&basename(x)))
        .collect()
}

fn xml_canon(tree: &FileTree) -> Vec<String> {
    tree.files_in(CONFIG_XML_BASEDIR, &is_xml)
        .into_iter()
        .filter(|x| !CONFIG_XML_PROTECTED_FILES.contains(&x.as_str()))
        .collect()
}

fn xml_mergeable(tree: &FileTree) -> Vec<String> {
    tree.files_in(CONFIG_XML_MERGEABLE_BASEDIR, &is_xml)
}

fn xml_toplevel(tree: &FileTree) -> Vec<String> {
    let names: Vec<String> = CONFIG_XML_PROTECTED_FILES
        .iter()
        .map(|f| basename(f))
        .collect();
    tree.files_in(ROOT, &is_xml)
        .into_iter()
        .filter(|x| names.contains(&basename(x)))
        .collect()
}

const XML_PROTECTED: &str = "xml protected";
const XML_TOPLEVEL: &str = "xml toplevel";

fn xml_protected_layout(tree: &FileTree) -> Maybe {
    let protected = xml_protected(tree);
    if protected.is_empty() {
        return Maybe::NoMatch;
    }
    let mut files = protected;
    files.extend(xml_canon(tree));
    Maybe::Match(XML_PROTECTED, same(files))
}

fn xml_canon_layout(tree: &FileTree) -> Maybe {
    let files = xml_canon(tree);
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("xml canon", same(files))
}

fn xml_mergeable_layout(tree: &FileTree) -> Maybe {
    let files = xml_mergeable(tree);
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("xml mergeable", same(files))
}

fn xml_toplevel_layout(tree: &FileTree) -> Maybe {
    let files = xml_toplevel(tree);
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match(
        XML_TOPLEVEL,
        pairs(
            files
                .iter()
                .map(|f| move_from_to(ROOT, CONFIG_XML_BASEDIR, f)),
        ),
    )
}

fn detect_allowed_xml(tree: &FileTree) -> bool {
    !xml_protected(tree).is_empty()
        || !xml_canon(tree).is_empty()
        || !xml_mergeable(tree).is_empty()
}

fn test_config_xml(ctx: &Ctx) -> Step<bool> {
    Ok(detect_allowed_xml(&ctx.tree) || !xml_toplevel(&ctx.tree).is_empty())
}

fn install_config_xml(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let layouts: [&dyn Fn() -> Maybe; 4] = [
        &|| xml_protected_layout(t),
        &|| xml_canon_layout(t),
        &|| xml_mergeable_layout(t),
        &|| xml_toplevel_layout(t),
    ];
    match first_match(&layouts) {
        Maybe::Match(kind, i) => {
            if kind == XML_PROTECTED || kind == XML_TOPLEVEL {
                ctx.prompt(format!(
                    "{CONFIG_XML}: this mod replaces protected input config files"
                ));
            }
            Ok(i)
        }
        _ => Ok(ctx.unresolvable(CONFIG_XML)),
    }
}

fn xml_allowed_in_multi(ctx: &Ctx) -> Vec<Instruction> {
    let t = &ctx.tree;
    let layouts: [&dyn Fn() -> Maybe; 3] = [
        &|| xml_protected_layout(t),
        &|| xml_canon_layout(t),
        &|| xml_mergeable_layout(t),
    ];
    match first_match(&layouts) {
        Maybe::Match(kind, i) => {
            if kind == XML_PROTECTED {
                ctx.prompt(format!(
                    "{CONFIG_XML}: this mod replaces protected input config files"
                ));
            }
            i
        }
        _ => Vec::new(),
    }
}

fn is_json(p: &str) -> bool {
    ext_is(p, ".json")
}

fn json_protected(tree: &FileTree) -> Vec<String> {
    CONFIG_JSON_PROTECTED_FILES
        .iter()
        .filter(|p| tree.path_in_tree(p))
        .map(|p| p.to_string())
        .collect()
}

fn json_toplevel(tree: &FileTree) -> Vec<String> {
    let names: Vec<String> = CONFIG_JSON_PROTECTED_FILES
        .iter()
        .map(|f| basename(f))
        .collect();
    tree.files_in(ROOT, &is_json)
        .into_iter()
        .filter(|j| names.contains(&basename(j)))
        .collect()
}

fn json_protected_layout(tree: &FileTree) -> Maybe {
    let files = json_protected(tree);
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    Maybe::Match("json protected", same(files))
}

fn json_toplevel_layout(tree: &FileTree) -> Maybe {
    let names: Vec<String> = json_toplevel(tree).iter().map(|p| basename(p)).collect();
    if names.is_empty() {
        return Maybe::NoMatch;
    }
    if names
        .iter()
        .any(|n| CONFIG_JSON_UNFIXABLE.contains(&n.as_str()))
    {
        return Maybe::Conflict;
    }
    Maybe::Match(
        "json toplevel",
        pairs(names.into_iter().map(|n| {
            let to = CONFIG_JSON_FIXABLE
                .iter()
                .find(|(name, _)| *name == n)
                .map(|(_, p)| p.to_string())
                .unwrap_or_default();
            (n, to)
        })),
    )
}

fn test_config_json(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    let in_protected_dirs = CONFIG_JSON_PROTECTED_DIRS
        .iter()
        .any(|d| !t.files_under(d, &is_json).is_empty());
    Ok(!json_protected(t).is_empty() || !json_toplevel(t).is_empty() || in_protected_dirs)
}

fn install_config_json(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let layouts: [&dyn Fn() -> Maybe; 2] =
        [&|| json_protected_layout(t), &|| json_toplevel_layout(t)];
    match first_match(&layouts) {
        Maybe::Match(_, i) => {
            ctx.prompt(format!(
                "{CONFIG_JSON}: this mod replaces protected config files"
            ));
            Ok(i)
        }
        _ => Ok(ctx.unresolvable(CONFIG_JSON)),
    }
}

fn json_allowed_in_multi(ctx: &Ctx) -> Vec<Instruction> {
    match json_protected_layout(&ctx.tree) {
        Maybe::Match(_, i) => {
            ctx.prompt(format!(
                "{CONFIG_JSON}: this mod replaces protected config files"
            ));
            i
        }
        _ => Vec::new(),
    }
}

fn test_ini(ctx: &Ctx) -> Step<bool> {
    let files = ctx.tree.source_paths();
    if !files.iter().any(|f| extname(f).to_lowercase() == ".ini") {
        return Ok(false);
    }
    if files
        .iter()
        .any(|f| basename(f).contains(CET_INIT) || extname(f) == REDS_EXT)
    {
        return Ok(false);
    }
    Ok(!files.iter().any(|f| f == CET_GLOBAL_INI))
}

fn install_ini(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let files = ctx.tree.source_paths();
    let inis: Vec<String> = files
        .iter()
        .filter(|f| extname(f) == ".ini")
        .cloned()
        .collect();
    // V2077 reads the first INI file and treats the mod as a ReShade preset unless the file starts with a
    // `[section]` or `#comment` line.
    let reshade = match inis.first() {
        Some(first) => {
            let text = ctx.read_all(std::slice::from_ref(first))?.remove(0);
            let mut chars = text.chars();
            let starts_like_ini = matches!(chars.next(), Some('[') | Some('#'))
                && chars
                    .next()
                    .is_some_and(|c| !matches!(c, '\n' | '\r' | '\u{2028}' | '\u{2029}'));
            !starts_like_ini
        }
        // V2077 can't read a file here and stops with an error; this archive has an `.INI` in other case only.
        None => return refuse(format!("{INI}: unable to read the INI file")),
    };
    let mut i: Vec<Instruction> = inis
        .iter()
        .map(|f| {
            let dest = if reshade {
                join(&[RESHADE_BASEDIR, &basename(f)])
            } else {
                join(&[CONFIG_INI_BASEDIR, &basename(f)])
            };
            Instruction::Copy(f.clone(), dest)
        })
        .collect();
    if reshade {
        static SHADER_PREFIX: LazyLock<Regex> =
            LazyLock::new(|| Regex::new(r".*reshade-shaders").unwrap());
        for f in files
            .iter()
            .filter(|f| f.contains(RESHADE_SHADER_DIRNAME) && !f.ends_with(SEP))
        {
            let rest = SHADER_PREFIX
                .replacen(f, 1, RESHADE_SHADER_DIRNAME)
                .to_string();
            i.push(Instruction::Copy(
                f.clone(),
                join(&[RESHADE_BASEDIR, &rest]),
            ));
        }
    }
    Ok(i)
}

//
// Presets
//

fn preset_move(dir: &str, file: &str) -> Instruction {
    Instruction::Copy(file.to_string(), join(&[dir, &basename(file)]))
}

fn decode_presets(ctx: &Ctx, kind: &'static str, dir: &str) -> Step<Maybe> {
    let candidates = ctx.tree.files_in(dir, &|p| ext_is(p, PRESET_EXT));
    let texts = ctx.read_all(&candidates)?;
    let fem_dir = join(&[PRESET_UNLOCKER_BASEDIR, "female"]);
    let masc_dir = join(&[PRESET_UNLOCKER_BASEDIR, "male"]);
    let mut i = Vec::new();
    for (file, text) in candidates.iter().zip(&texts) {
        let masc = || {
            PRESET_MASC
                .is_match(text)
                .then(|| preset_move(&masc_dir, file))
        };
        let placed = match serde_json::from_str::<serde_json::Value>(text) {
            Ok(value) => {
                let keys = json_keys(&value);
                if PRESET_CYBERCAT_REQUIRED_KEYS
                    .iter()
                    .all(|k| keys.iter().any(|x| x == k))
                {
                    Some(preset_move(PRESET_CYBERCAT_BASEDIR, file))
                } else {
                    masc()
                }
            }
            Err(_) => PRESET_FEM
                .is_match(text)
                .then(|| preset_move(&fem_dir, file))
                .or_else(masc),
        };
        i.extend(placed);
    }
    if i.is_empty() {
        return Ok(Maybe::NoMatch);
    }
    if i.len() != candidates.len() {
        return Ok(Maybe::Conflict);
    }
    Ok(Maybe::Match(kind, i))
}

/// JavaScript's `Object.keys` of a parsed JSON value.
fn json_keys(value: &serde_json::Value) -> Vec<String> {
    match value {
        serde_json::Value::Object(map) => map.keys().cloned().collect(),
        serde_json::Value::Array(items) => (0..items.len()).map(|n| n.to_string()).collect(),
        serde_json::Value::String(s) => (0..s.encode_utf16().count())
            .map(|n| n.to_string())
            .collect(),
        _ => Vec::new(),
    }
}

fn install_preset(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let is_preset = |p: &str| ext_is(p, PRESET_EXT);
    let cybercat = t.files_in(PRESET_CYBERCAT_BASEDIR, &is_preset);
    if !cybercat.is_empty() {
        return Ok(same(cybercat));
    }
    let mut unlocker = t.files_in(&join(&[PRESET_UNLOCKER_BASEDIR, "female"]), &is_preset);
    unlocker.extend(t.files_in(&join(&[PRESET_UNLOCKER_BASEDIR, "male"]), &is_preset));
    if !unlocker.is_empty() {
        return Ok(same(unlocker));
    }
    for (kind, dir) in [
        ("preset legacy unlocker", PRESET_UNLOCKER_BASEDIR),
        ("preset toplevel", ROOT),
    ] {
        match decode_presets(ctx, kind, dir)? {
            Maybe::Match(_, i) => return Ok(i),
            Maybe::Conflict => return Ok(ctx.unresolvable(PRESET)),
            Maybe::NoMatch => {}
        }
    }
    Ok(ctx.unresolvable(PRESET))
}

//
// AMM
//

fn amm_files(tree: &FileTree, dir: &str, ext: &str) -> Vec<String> {
    tree.find_all_subdirs_with_some(dir, &|p| ext_is(p, ext))
        .iter()
        .flat_map(|d| tree.all_files_under(d))
        .collect()
}

fn amm_canon_layout(tree: &FileTree) -> Maybe {
    let mut files = amm_files(tree, &join(&[AMM_BASEDIR, AMM_CUSTOMS_DIRNAME]), ".lua");
    files.extend(amm_files(
        tree,
        &join(&[AMM_BASEDIR, AMM_USERMOD_DIRNAME]),
        ".json",
    ));
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    if files.len() != tree.subtree_from(AMM_BASEDIR).file_count() {
        return Maybe::Conflict;
    }
    let mut i = same(files);
    i.extend(archive_canon_allowed_in_multi(tree));
    Maybe::Match("amm canon", i)
}

fn amm_toplevel_canon_subdir_layout(tree: &FileTree) -> Maybe {
    let mut files = amm_files(tree, AMM_CUSTOMS_DIRNAME, ".lua");
    files.extend(amm_files(tree, AMM_USERMOD_DIRNAME, ".json"));
    if files.is_empty() {
        return Maybe::NoMatch;
    }
    let mut i = pairs(files.iter().map(|f| move_from_to(ROOT, AMM_BASEDIR, f)));
    i.extend(archive_toplevel_extras(tree));
    Maybe::Match("amm toplevel canon subdir", i)
}

fn amm_toplevel_layout(ctx: &Ctx) -> Step<Maybe> {
    let t = &ctx.tree;
    let candidates = t.files_in(ROOT, &|p| ext_is(p, ".json") || ext_is(p, ".lua"));
    let texts = ctx.read_all(&candidates)?;
    let mut i = Vec::new();
    for (file, text) in candidates.iter().zip(&texts) {
        if ext_is(file, ".json") {
            // V2077 uses `JSON.parse`, which throws on invalid JSON and fails the whole install.
            let value: serde_json::Value = serde_json::from_str(text)
                .map_err(|e| Stop::Refused(format!("{AMM}: {file} is not valid JSON: {e}")))?;
            if value.is_null() {
                return refuse(format!("{AMM}: {file} is null"));
            }
            let keys = json_keys(&value);
            if let Some((_, dir)) = amm_json_kinds().into_iter().find(|(required, _)| {
                keys.len() >= required.len() && required.iter().all(|k| keys.iter().any(|x| x == k))
            }) {
                i.push(Instruction::Copy(
                    file.clone(),
                    join(&[&dir, &basename(file)]),
                ));
            }
        } else if let Some((_, dir)) = amm_lua_kinds()
            .iter()
            .find(|(required, _)| required.iter().all(|r| r.is_match(text)))
        {
            i.push(Instruction::Copy(
                file.clone(),
                join(&[dir, &basename(file)]),
            ));
        }
    }
    if i.is_empty() {
        return Ok(Maybe::NoMatch);
    }
    if i.len() != candidates.len() {
        return Ok(Maybe::Conflict);
    }
    i.extend(archive_toplevel_extras(t));
    Ok(Maybe::Match("amm toplevel", i))
}

fn detect_amm_toplevel_canon_subdir(tree: &FileTree) -> bool {
    !tree
        .find_direct_subdirs_with_some(AMM_CUSTOMS_DIRNAME, &|p| ext_is(p, ".lua"))
        .is_empty()
        || !tree
            .find_direct_subdirs_with_some(AMM_USERMOD_DIRNAME, &|p| ext_is(p, ".json"))
            .is_empty()
}

fn test_amm(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    if t.dir_in_tree(AMM_BASEDIR) || detect_amm_toplevel_canon_subdir(t) {
        return Ok(true);
    }
    if t.files_in(ROOT, &|p| ext_is(p, ".json") || ext_is(p, ".lua"))
        .is_empty()
    {
        return Ok(false);
    }
    Ok(matches!(amm_toplevel_layout(ctx)?, Maybe::Match(..)))
}

fn install_amm(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let layouts: [&dyn Fn() -> Maybe; 2] = [&|| amm_canon_layout(t), &|| {
        amm_toplevel_canon_subdir_layout(t)
    }];
    let chosen = match first_match(&layouts) {
        Maybe::Match(k, i) => Maybe::Match(k, i),
        _ => amm_toplevel_layout(ctx)?,
    };
    match chosen {
        Maybe::Match(_, i) => Ok(i),
        _ => Ok(ctx.unresolvable(AMM)),
    }
}

//
// REDmod
//

fn is_info_json(p: &str) -> bool {
    path_eq(REDMOD_INFO, &basename(p))
}

/// The info file of the REDmod in `dir`, spelled as the archive spells it.
fn info_json_in(tree: &FileTree, dir: &str) -> Step<String> {
    tree.files_in(dir, &is_info_json)
        .into_iter()
        .next()
        .ok_or_else(|| Stop::Refused(format!("{REDMOD}: there is no {REDMOD_INFO} in {dir}")))
}

fn has_redmod_subtype_dir(tree: &FileTree, dir: &str) -> bool {
    tree.subdir_names_in(dir)
        .iter()
        .any(|d| path_in(&REDMOD_SUBTYPE_DIRNAMES, d))
}

fn canon_redmod_dirs(tree: &FileTree) -> Vec<String> {
    tree.find_direct_subdirs_with_some(REDMOD_BASEDIR, &is_info_json)
}

fn named_redmod_dirs(tree: &FileTree) -> Vec<String> {
    tree.find_direct_subdirs_with_some(ROOT, &is_info_json)
        .into_iter()
        .filter(|d| has_redmod_subtype_dir(tree, d))
        .collect()
}

fn detect_toplevel_redmod(tree: &FileTree) -> bool {
    tree.dir_with_some_in(ROOT, &is_info_json) && has_redmod_subtype_dir(tree, ROOT)
}

fn detect_redmod(tree: &FileTree) -> bool {
    tree.dir_in_tree(REDMOD_BASEDIR)
        || !named_redmod_dirs(tree).is_empty()
        || detect_toplevel_redmod(tree)
}

struct RedmodInfo {
    name: String,
    /// The `type` of every `customSounds` entry.
    sound_types: Vec<String>,
}

const REDMOD_AUDIO_TYPES: [&str; 9] = [
    "mod_skip",
    "mod_sfx_2d",
    "mod_sfx_city",
    "mod_sfx_low_occlusion",
    "mod_sfx_occlusion",
    "mod_sfx_radio",
    "mod_sfx_room",
    "mod_sfx_street",
    "mod_sfx_ui",
];

/// V2077's `decodeREDmodInfo`: `name` and `version` must be strings, `customSounds` entries need a `name` and a
/// known `type`.
fn decode_redmod_info(text: &str, path: &str) -> Result<RedmodInfo, String> {
    let fail = |why: &str| format!("Error decoding {path}: {why}");
    let value: serde_json::Value = serde_json::from_str(text).map_err(|e| fail(&e.to_string()))?;
    let name = value
        .get("name")
        .and_then(|v| v.as_str())
        .ok_or_else(|| fail("name is not a string"))?;
    value
        .get("version")
        .and_then(|v| v.as_str())
        .ok_or_else(|| fail("version is not a string"))?;
    if let Some(d) = value.get("description") {
        d.as_str()
            .ok_or_else(|| fail("description is not a string"))?;
    }
    let mut sound_types = Vec::new();
    if let Some(sounds) = value.get("customSounds") {
        for sound in sounds
            .as_array()
            .ok_or_else(|| fail("customSounds is not an array"))?
        {
            sound
                .get("name")
                .and_then(|v| v.as_str())
                .ok_or_else(|| fail("a custom sound has no name"))?;
            let kind = sound
                .get("type")
                .and_then(|v| v.as_str())
                .filter(|t| REDMOD_AUDIO_TYPES.contains(t));
            sound_types.push(
                kind.ok_or_else(|| fail("a custom sound has an unknown type"))?
                    .to_string(),
            );
        }
    }
    Ok(RedmodInfo {
        name: name.to_string(),
        sound_types,
    })
}

fn move_all(from: &str, to: &str, files: &[String]) -> Vec<Instruction> {
    pairs(files.iter().map(|f| move_from_to(from, to, f)))
}

/// One REDmod (V2077's `singleModPipeline`); `Err` is the reason the REDmod is invalid.
fn single_redmod(ctx: &Ctx, src: &str) -> Step<Result<Vec<Instruction>, String>> {
    let t = &ctx.tree;
    let info_path = info_json_in(t, src)?;
    let text = ctx.read_all(std::slice::from_ref(&info_path))?.remove(0);
    let info = match decode_redmod_info(&text, &info_path) {
        Ok(info) => info,
        Err(e) => return Ok(Err(e)),
    };
    let dest = join(&[REDMOD_BASEDIR, &info.name]).replace('.', "_");
    let mut i = Vec::new();

    let archives = t.files_under(&join(&[src, "archives"]), &|p| {
        path_in(&[ARCHIVE_EXT, XL_EXT], &extname(p))
    });
    i.extend(move_all(src, &dest, &archives));

    let sounds = t.files_under(&join(&[src, "customSounds"]), &|p| {
        path_in(&[".wav"], &extname(p))
    });
    let skipped = info.sound_types.iter().filter(|t| *t == "mod_skip").count();
    let requires_sounds = skipped != info.sound_types.len();
    if requires_sounds != !sounds.is_empty() {
        return Ok(Err(format!(
            "customSounds sublayout: {{\"soundFilesRequiredPresent\":{requires_sounds},\"hasSoundFiles\":{}}}!",
            !sounds.is_empty()
        )));
    }
    let sound_instructions = move_all(src, &dest, &sounds);
    if !info.sound_types.is_empty()
        && skipped == info.sound_types.len()
        && sound_instructions.is_empty()
    {
        i.push(Instruction::Mkdir(join(&[&dest, "customSounds"])));
    } else {
        i.extend(sound_instructions);
    }

    let scripts_dir = join(&[src, "scripts"]);
    let is_script = |p: &str| path_in(&[".script", ".ws"], &extname(p));
    let scripts = t.files_under(&scripts_dir, &is_script);
    let valid: Vec<String> = REDMOD_SCRIPT_SUBDIRS
        .iter()
        .flat_map(|s| t.files_under(&join(&[&scripts_dir, s]), &is_script))
        .collect();
    if scripts.len() != valid.len() {
        let invalid: Vec<&String> = scripts
            .iter()
            .filter(|s| !valid.iter().any(|v| path_eq(v, s)))
            .collect();
        return Ok(Err(format!(
            "Script sublayout: these files don't look like valid REDmod scripts: {}",
            invalid
                .iter()
                .map(|s| s.as_str())
                .collect::<Vec<_>>()
                .join(", ")
        )));
    }
    i.extend(move_all(src, &dest, &scripts));

    let tweaks_dir = join(&[src, "tweaks"]);
    let is_tweak = |p: &str| path_in(&[".tweak"], &extname(p));
    let tweaks = t.files_under(&tweaks_dir, &is_tweak);
    let valid: Vec<String> = REDMOD_TWEAK_SUBDIRS
        .iter()
        .flat_map(|s| t.files_under(&join(&[&tweaks_dir, s]), &is_tweak))
        .collect();
    if tweaks.len() != valid.len() {
        let invalid: Vec<&String> = tweaks
            .iter()
            .filter(|s| !valid.iter().any(|v| path_eq(v, s)))
            .collect();
        return Ok(Err(format!(
            "Tweak Layout: these files don't look like valid REDmod tweaks: {}",
            invalid
                .iter()
                .map(|s| s.as_str())
                .collect::<Vec<_>>()
                .join(", ")
        )));
    }
    i.extend(move_all(src, &dest, &tweaks));

    i.push(Instruction::Copy(info_path, join(&[&dest, REDMOD_INFO])));

    let mut extras = t.files_in(src, &|p| !is_info_json(p));
    for sub in t
        .subdir_names_in(src)
        .iter()
        .filter(|d| !path_in(&REDMOD_SUBTYPE_DIRNAMES, d))
    {
        extras.extend(t.all_files_under(&join(&[src, sub])));
    }
    i.extend(move_all(src, &dest, &extras));
    i.push(Instruction::Attribute);

    let destinations: Vec<String> = i
        .iter()
        .filter_map(|x| x.destination().map(String::from))
        .collect();
    let dest_tree = FileTree::from_paths(&destinations);
    let has_subdir = dest_tree
        .subdir_names_in(&dest)
        .iter()
        .any(|d| path_in(&REDMOD_SUBTYPE_DIRNAMES, d));
    let sounds_placeholder = destinations
        .iter()
        .any(|d| path_eq(&join(&[&dest, "customSounds"]), d));
    if !(has_subdir || sounds_placeholder) {
        return Ok(Err(
            "REDmods require at least one mod file or placeholder in addition to an info.json, mod seems invalid".into(),
        ));
    }
    Ok(Ok(i))
}

/// V2077's `instructionsForLayoutsPipeline`; `canon_only` is the MultiType variant.
fn redmod_instructions(ctx: &Ctx, canon_only: bool) -> Step<Result<Vec<Instruction>, String>> {
    let t = &ctx.tree;
    let dirs: Vec<String> = if t.dir_in_tree(REDMOD_BASEDIR) {
        let valid = canon_redmod_dirs(t);
        let invalid: Vec<String> = t
            .subdirs_in(REDMOD_BASEDIR)
            .into_iter()
            .filter(|d| !valid.iter().any(|v| path_eq(v, d)))
            .collect();
        if !invalid.is_empty() {
            return Ok(Err(format!(
                "{REDMOD}: Canon Layout: these directories don't look like valid REDmods: {}",
                invalid.join(", ")
            )));
        }
        valid
    } else if canon_only {
        return Ok(Err(format!("{REDMOD}: No REDmod layout found! This shouldn't happen, we already tested we should handle this!")));
    } else if !named_redmod_dirs(t).is_empty() {
        named_redmod_dirs(t)
    } else if detect_toplevel_redmod(t) {
        vec![ROOT.to_string()]
    } else {
        return Ok(Err(format!("{REDMOD}: No REDmod layout found! This shouldn't happen, we already tested we should handle this!")));
    };
    // Ask for every info.json at once rather than one per round.
    let infos: Vec<String> = dirs
        .iter()
        .map(|d| info_json_in(t, d))
        .collect::<Step<_>>()?;
    ctx.read_all(&infos)?;
    let mut all = Vec::new();
    for dir in &dirs {
        match single_redmod(ctx, dir)? {
            Ok(i) => all.extend(
                i.into_iter()
                    .filter(|x| !matches!(x, Instruction::Attribute)),
            ),
            Err(e) => return Ok(Err(e)),
        }
    }
    all.push(Instruction::Mkdir(REDMOD_MODDED_DIR.to_string()));
    // The REDmod type attribute and the gathered REDmod info attribute.
    all.push(Instruction::Attribute);
    all.push(Instruction::Attribute);
    Ok(Ok(all))
}

fn install_redmod(ctx: &Ctx) -> Step<Vec<Instruction>> {
    match redmod_instructions(ctx, false)? {
        Ok(i) => Ok(i),
        Err(_) => refuse("Didn't Find Expected REDmod Installation!"),
    }
}

//
// MultiType
//

fn test_multitype(ctx: &Ctx) -> Step<bool> {
    let t = &ctx.tree;
    let kinds = [
        detect_canon_archives_allowed_externally(t),
        t.path_in_tree(AUDIOWARE_PREFIX),
        !json_protected(t).is_empty(),
        detect_allowed_xml(t),
        detect_cet_canon(t),
        t.dir_in_tree(REDMOD_BASEDIR),
        detect_allowed_redscript(t),
        detect_red4ext_canon_only(t),
        detect_red4ext_basedir(t),
        t.path_in_tree(TWEAK_XL_PREFIX),
    ];
    Ok(kinds.iter().filter(|k| **k).count() > 1)
}

fn install_multitype(ctx: &Ctx) -> Step<Vec<Instruction>> {
    let t = &ctx.tree;
    let mut all = json_allowed_in_multi(ctx);
    all.extend(xml_allowed_in_multi(ctx));
    for layout in [
        cet_lazy_layout(t),
        red4ext_basedir_layout(t, &ctx.info.name),
        red4ext_canon_layout(t),
    ] {
        all.extend(layout.instructions_or_empty());
    }
    all.extend(tweakxl_layout(t).instructions_or_empty());
    all.extend(audioware_layout(t).instructions_or_empty());
    all.extend(redscript_allowed_in_multi(t, &ctx.info.name));
    let redmods = if t.dir_in_tree(REDMOD_BASEDIR) {
        redmod_instructions(ctx, true)?
    } else {
        Ok(Vec::new())
    };
    let redmods = match redmods {
        Ok(i) => i,
        Err(e) => {
            return refuse(format!(
                "{MULTI_TYPE}: REDmod instructions failed, canceling installation: Error: {e}"
            ));
        }
    };
    all.extend(archive_canon_allowed_in_multi(t));
    all.extend(redmods);
    if all.is_empty() {
        return Ok(ctx.unresolvable(MULTI_TYPE));
    }
    Ok(all)
}
