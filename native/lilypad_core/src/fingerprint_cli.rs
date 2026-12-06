//! Stand-alone setup fingerprint tool, for checking a game folder without the app.
//!
//! ```text
//! lilypad-fingerprint scan <folder> [--exclude <glob>]... [--out <manifest.json>]
//! lilypad-fingerprint compare <expected.json> <actual.json>
//! ```
//! Paths in exclude patterns start with `Game/`, e.g. `--exclude "Game/**/*.log"`.

use std::process::ExitCode;
use std::sync::atomic::AtomicBool;

use lilypad_core::fingerprint::{self, Manifest, Root, ScanRequest};

fn usage() -> ExitCode {
    eprintln!("usage:\n  lilypad-fingerprint scan <folder> [--exclude <glob>]... [--out <manifest.json>]\n  lilypad-fingerprint compare <expected.json> <actual.json>");
    ExitCode::from(2)
}

fn read_manifest(path: &str) -> Result<Manifest, String> {
    let bytes = std::fs::read(path).map_err(|e| format!("{path}: {e}"))?;
    serde_json::from_slice(&bytes).map_err(|e| format!("{path}: {e}"))
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.first().map(String::as_str) {
        Some("scan") if args.len() >= 2 => {
            let mut exclude = Vec::new();
            let mut out = None;
            let mut rest = args[2..].iter();
            while let Some(arg) = rest.next() {
                match (arg.as_str(), rest.next()) {
                    ("--exclude", Some(glob)) => exclude.push(glob.clone()),
                    ("--out", Some(path)) => out = Some(path.clone()),
                    _ => return usage(),
                }
            }
            let request = ScanRequest {
                roots: vec![Root {
                    name: "Game".into(),
                    path: args[1].clone(),
                }],
                exclude,
                cache: vec![],
                threads: 0,
            };
            let manifest = match fingerprint::scan(&request, &AtomicBool::new(false), &|_| {}) {
                Ok(m) => m,
                Err(e) => {
                    eprintln!("error: {e}");
                    return ExitCode::FAILURE;
                }
            };
            println!(
                "{}  ({} files, {} bytes, {} skipped)",
                manifest.fingerprint,
                manifest.file_count,
                manifest.total_size,
                manifest.skipped.len()
            );
            if let Some(out) = out {
                if let Err(e) = std::fs::write(&out, serde_json::to_vec_pretty(&manifest).unwrap())
                {
                    eprintln!("error: {out}: {e}");
                    return ExitCode::FAILURE;
                }
            }
            ExitCode::SUCCESS
        }
        Some("compare") if args.len() == 3 => {
            let (expected, actual) = match (read_manifest(&args[1]), read_manifest(&args[2])) {
                (Ok(e), Ok(a)) => (e, a),
                (Err(e), _) | (_, Err(e)) => {
                    eprintln!("error: {e}");
                    return ExitCode::FAILURE;
                }
            };
            let cmp = fingerprint::compare(&expected, &actual);
            if cmp.same {
                println!("same setup ({})", cmp.actual_fingerprint);
                return ExitCode::SUCCESS;
            }
            println!(
                "different setup: {} missing, {} extra, {} changed",
                cmp.missing.len(),
                cmp.extra.len(),
                cmp.changed.len()
            );
            for f in &cmp.missing {
                println!("  missing  {}/{}", f.root, f.path);
            }
            for f in &cmp.extra {
                println!("  extra    {}/{}", f.root, f.path);
            }
            for f in &cmp.changed {
                println!("  changed  {}/{}", f.root, f.path);
            }
            ExitCode::from(1)
        }
        _ => usage(),
    }
}
