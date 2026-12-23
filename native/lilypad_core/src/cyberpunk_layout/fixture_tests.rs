//! V2077's own example mods (from its test suite, GPL-3.0), each with the result V2077 gives: where every file
//! goes, whether V2077 asks the user first, or why it refuses. The fixture was exported from V2077 0.13.3's Jest
//! examples; one example's file list held an empty directory (`quest_mod\tools\runtimes\win\lib\netcoreapp2.0`)
//! that V2077 copies as if it were a file, and that entry was left out because Lilypad's file lists hold files only.
//! Which installer V2077 names isn't compared: a few examples are named after the installer they exercise, though
//! V2077's pipeline picks the MultiType installer for them first, with the same result.

use super::{plan, PlanRequest, PlanResult};
use serde::Deserialize;
use std::collections::HashMap;

#[derive(Deserialize)]
struct Example {
    name: String,
    archive: String,
    files: Vec<String>,
    #[serde(default)]
    contents: HashMap<String, String>,
    expect: Expect,
}

#[derive(Deserialize)]
struct Expect {
    planned: Option<Vec<(String, String)>>,
    #[serde(default)]
    prompted: bool,
    refused: Option<String>,
}

fn run(example: &Example) -> Result<PlanResult, String> {
    let mut request =
        // V2077 sees the archive's name without its extension; Lilypad passes the downloaded file's name.
        PlanRequest { archive_name: format!("{}.zip", example.archive), files: example.files.clone(), contents: HashMap::new() };
    for _ in 0..3 {
        match plan(&request) {
            PlanResult::NeedContents { paths } => {
                for path in paths {
                    let key = path.replace('/', "\\");
                    let text = example
                        .contents
                        .get(&key)
                        .ok_or_else(|| format!("asked for {path}, which has no text"))?;
                    request.contents.insert(path, text.clone());
                }
            }
            result => return Ok(result),
        }
    }
    Err("still asking for file contents after three rounds".into())
}

fn check(example: &Example) -> Result<(), String> {
    let result = run(example)?;
    match (&example.expect, result) {
        (
            Expect {
                refused: Some(message),
                ..
            },
            PlanResult::Refused { message: got, .. },
        ) => {
            if &got != message {
                return Err(format!("refused with {got:?}, expected {message:?}"));
            }
        }
        (
            Expect {
                planned: Some(expected),
                prompted,
                ..
            },
            PlanResult::Planned {
                installer,
                files,
                prompted: asked,
            },
        ) => {
            let mut got: Vec<(String, String)> = files
                .into_iter()
                .map(|f| {
                    (
                        f.source.replace('/', "\\"),
                        f.destination.replace('/', "\\"),
                    )
                })
                .collect();
            got.sort();
            let mut expected = expected.clone();
            expected.sort();
            if got != expected {
                return Err(format!(
                    "installer {installer}: got {got:#?}\nexpected {expected:#?}"
                ));
            }
            if *prompted != !asked.is_empty() {
                return Err(format!("expected prompted = {prompted}, got {asked:?}"));
            }
        }
        (_, other) => return Err(format!("got {other:?}")),
    }
    Ok(())
}

#[test]
fn every_v2077_example_is_planned_like_v2077() {
    let examples: Vec<Example> =
        serde_json::from_str(include_str!("../../tests/fixtures/v2077_examples.json")).unwrap();
    assert_eq!(examples.len(), 271);
    let failures: Vec<String> = examples
        .iter()
        .filter_map(|e| check(e).err().map(|why| format!("{}: {why}", e.name)))
        .collect();
    assert!(
        failures.is_empty(),
        "{} of {} examples differ:\n\n{}",
        failures.len(),
        examples.len(),
        failures.join("\n\n")
    );
}

#[test]
fn every_redmod_info_json_is_asked_for_at_once_as_the_archive_spells_it() {
    let files = [
        "a/info.json",
        "a/archives/a.archive",
        "b/Info.json",
        "b/archives/b.archive",
    ];
    let request = PlanRequest {
        archive_name: "two.zip".into(),
        files: files.iter().map(|f| f.to_string()).collect(),
        contents: HashMap::new(),
    };
    match plan(&request) {
        PlanResult::NeedContents { paths } => assert_eq!(paths, ["a/info.json", "b/Info.json"]),
        other => panic!("got {other:?}"),
    }
}

#[test]
fn a_redmod_whose_info_json_has_capitals_is_installed() {
    let request = PlanRequest {
        archive_name: "foo.zip".into(),
        files: vec![
            "mods/Foo/Info.json".into(),
            "mods/Foo/archives/foo.archive".into(),
        ],
        contents: HashMap::from([(
            "mods/Foo/Info.json".into(),
            r#"{"name": "Foo", "version": "1.0.0"}"#.into(),
        )]),
    };
    match plan(&request) {
        PlanResult::Planned { files, .. } => {
            let info = files.iter().find(|f| f.source == "mods/Foo/Info.json");
            assert_eq!(info.unwrap().destination, "mods/Foo/info.json");
        }
        other => panic!("got {other:?}"),
    }
}
