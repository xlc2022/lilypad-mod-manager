!!! tip "Work in progress"
    This page is a work in progress. If you'd like to contribute, please make a pull request. 

## General Info

- Name: Cyberpunk 2077
- Release Date: 10 December 2020
- Engine: REDEngine 4

## Stores and Ids

- [Steam](https://store.steampowered.com/app/1091500/Cyberpunk_2077/): `1091500`
- [GOG](https://www.gog.com/game/cyberpunk_2077): `1423049311`
- [Epic Games](https://store.epicgames.com/en-US/p/cyberpunk-2077): `Ginger`

## Overview of Mod loading process(es)

## Uploaded Files Structure

Where the files of an archive go is decided by `native/lilypad_core/src/cyberpunk_layout`, a Rust port of the
installers of Vortex's Cyberpunk extension (V2077 0.13.3, GPL-3.0). Collections made with Vortex assume those
rules. `CyberpunkLayoutInstaller` (after the FOMOD installer) hands the planner the file list and archive name,
reads the files it asks for (REDmod `info.json`, AMM `.json`/`.lua`, `.preset` and `.ini` files) and records the
plan. The tests in `fixture_tests.rs` run all 271 of V2077's own examples. Where V2077 would ask the user, the plan
installs anyway and logs the question; where V2077 refuses, the installer throws `CyberpunkModRefusedException`.

## Additional Considerations for Manager

## Essential Mods & Tools

## Deployment Strategy

## Work To Do

## Misc Notes
