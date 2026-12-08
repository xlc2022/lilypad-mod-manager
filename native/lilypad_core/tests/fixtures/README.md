# Test fixtures

`v2077_examples.json` holds the example mods from the test suite of Vortex's Cyberpunk 2077 extension, V2077
(<https://github.com/E1337Kat/cyberpunk2077_ext_redux>, version 0.13.3, GPL-3.0, like Lilypad), with the result V2077
gives for each: where every file goes, whether V2077 asks the user first, or the message it refuses with. They were
exported by running V2077's own Jest tests and recording what its installers returned. The Rust port in
`src/cyberpunk_layout` must give the same result for every example (`fixture_tests.rs`).
