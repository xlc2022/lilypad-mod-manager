//! Generates the C# P/Invoke declarations for the exported functions in `src/lib.rs`.
//!
//! The file is written to `src/NexusMods.Native/NativeMethods.g.cs` and checked in, so the .NET build never needs to
//! run this. It is only rewritten when its contents change, so .NET doesn't rebuild for nothing.

use std::path::PathBuf;

fn main() {
    println!("cargo:rerun-if-changed=src/lib.rs");
    println!("cargo:rerun-if-changed=src/db.rs");
    println!("cargo:rerun-if-changed=src/file_store_ffi.rs");
    println!("cargo:rerun-if-changed=src/query.rs");

    let out_dir = PathBuf::from(std::env::var("OUT_DIR").unwrap());
    let generated = out_dir.join("NativeMethods.g.cs");

    csbindgen::Builder::default()
        .input_extern_file("src/lib.rs")
        .input_extern_file("src/db.rs")
        .input_extern_file("src/file_store_ffi.rs")
        .input_extern_file("src/query.rs")
        .csharp_dll_name("lilypad_core")
        .csharp_namespace("NexusMods.Native")
        .csharp_class_name("NativeMethods")
        .csharp_class_accessibility("internal")
        .csharp_use_function_pointer(true)
        .generate_csharp_file(&generated)
        .expect("csbindgen failed");

    let target = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../src/NexusMods.Native/NativeMethods.g.cs");
    let new_contents = std::fs::read_to_string(&generated).unwrap();
    let old_contents = std::fs::read_to_string(&target).unwrap_or_default();
    if new_contents != old_contents && target.parent().map(|p| p.is_dir()).unwrap_or(false) {
        std::fs::write(&target, new_contents).unwrap();
    }
}
