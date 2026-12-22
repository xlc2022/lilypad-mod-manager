//! The C ABI of the file store ([`crate::file_store`]), wrapped by `NexusMods.Native.FileStore.NativeFileStore`.
//!
//! Requests and results are JSON like in the rest of the library, except for hashes and file contents, which cross as
//! they are. A file the store doesn't have returns [`LP_STORE_MISSING`] with its hash (8 bytes, little-endian).

use std::collections::HashSet;
use std::ffi::c_void;
use std::path::PathBuf;
use std::sync::atomic::AtomicBool;

use serde::{Deserialize, Serialize};

use crate::apply;
use crate::file_store::{FileStore, StoreError};
use crate::fingerprint::{Progress, ScanError};
use crate::folder_change;
use crate::nx::NxStream;
use crate::{
    guarded_raw as guarded, slice, LpBuffer, LpCancel, LpProgressCallback, LP_CANCELLED, LP_ERROR,
};

/// The store doesn't have the file; the output holds its hash.
pub const LP_STORE_MISSING: i32 = 5;

/// An open file store.
pub struct LpFileStore {
    store: FileStore,
}

/// A stored file being read.
pub struct LpFileStream {
    stream: NxStream,
}

type Failure = (i32, Vec<u8>);

fn failure(message: impl ToString) -> Failure {
    (LP_ERROR, message.to_string().into_bytes())
}

fn scan_error(error: ScanError) -> Failure {
    match error {
        ScanError::Cancelled => (LP_CANCELLED, Vec::new()),
        other => failure(other),
    }
}

fn store_error(error: StoreError) -> Failure {
    match error {
        StoreError::Missing(hash) => (LP_STORE_MISSING, hash.to_le_bytes().to_vec()),
        StoreError::Failed(error) => scan_error(error),
    }
}

fn parse<'a, T: Deserialize<'a>>(request: &'a [u8]) -> Result<T, Failure> {
    serde_json::from_slice(request).map_err(|e| failure(format!("bad request: {e}")))
}

fn json(result: &impl Serialize) -> Result<Vec<u8>, Failure> {
    serde_json::to_vec(result).map_err(failure)
}

unsafe fn hashes<'a>(hashes: *const u64, count: usize) -> &'a [u64] {
    if hashes.is_null() || count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(hashes, count)
    }
}

static NEVER: AtomicBool = AtomicBool::new(false);

unsafe fn flag<'a>(cancel: *const LpCancel) -> &'a AtomicBool {
    cancel.as_ref().map(|c| &c.flag).unwrap_or(&NEVER)
}

/// A file's hash, and where to read it from or write it to.
#[derive(Deserialize)]
struct FileAt(u64, String);

fn paths(files: Vec<FileAt>) -> Vec<(u64, PathBuf)> {
    files
        .into_iter()
        .map(|FileAt(hash, path)| (hash, PathBuf::from(path)))
        .collect()
}

/// Passes progress to the caller. The context crosses as a number, because pointers can't go to worker threads.
fn reporter(progress: Option<LpProgressCallback>, context: usize) -> impl Fn(Progress) + Sync {
    move |p: Progress| {
        if let Some(callback) = progress {
            callback(
                context as *mut c_void,
                p.files_done,
                p.files_total,
                p.bytes_done,
                p.bytes_total,
            );
        }
    }
}

#[derive(Deserialize)]
struct AddRequest {
    files: Vec<FileAt>,
    deduplicate: bool,
}

/// Opens the file store in the folders given as a UTF-8 JSON list of paths, and writes its handle to `out_store`. The
/// output is a JSON list of `file_store::ArchiveProblem`: archives that couldn't be read.
///
/// # Safety
/// `folders` must point to `folders_len` readable bytes; `out_store` and `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_open(
    folders: *const u8,
    folders_len: usize,
    out_store: *mut *mut LpFileStore,
    out: *mut LpBuffer,
) -> i32 {
    let folders = slice(folders, folders_len);
    guarded(out, move || {
        let folders: Vec<PathBuf> = parse(folders)?;
        let (store, problems) = FileStore::open(folders).map_err(scan_error)?;
        let output = json(&problems)?;
        *out_store = Box::into_raw(Box::new(LpFileStore { store }));
        Ok(output)
    })
}

/// Closes a file store. Open streams stay usable.
///
/// # Safety
/// `store` must come from [`lp_store_open`], must not be in use by a running call, and must not be closed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_store_close(store: *mut LpFileStore) {
    if !store.is_null() {
        drop(Box::from_raw(store));
    }
}

/// Looks for archives added, changed or removed by someone else. The output is as for [`lp_store_open`].
///
/// # Safety
/// `store` must be an open store; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_reload(store: *const LpFileStore, out: *mut LpBuffer) -> i32 {
    let store = &(*store).store;
    guarded(out, move || json(&store.reload().map_err(scan_error)?))
}

/// Returns 1 if the store has a file, else 0.
///
/// # Safety
/// `store` must be an open store.
#[no_mangle]
pub unsafe extern "C" fn lp_store_have(store: *const LpFileStore, hash: u64) -> u8 {
    (*store).store.have(hash) as u8
}

/// Says which archive a file is in. The output is a JSON `file_store::Location`.
///
/// # Safety
/// `store` must be an open store; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_locate(
    store: *const LpFileStore,
    hash: u64,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    guarded(out, move || match store.locate(hash) {
        Some(location) => json(&location),
        None => Err(store_error(StoreError::Missing(hash))),
    })
}

/// Stores files. `request` is a UTF-8 JSON `AddRequest`: `{"files": [[hash, source path], ...], "deduplicate": bool}`.
///
/// # Safety
/// `store` must be an open store; `request` must point to `request_len` readable bytes; `cancel` must be null or a
/// live token; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_add(
    store: *const LpFileStore,
    request: *const u8,
    request_len: usize,
    cancel: *const LpCancel,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let request = slice(request, request_len);
    let cancel = flag(cancel);
    guarded(out, move || {
        let request: AddRequest = parse(request)?;
        store
            .add(&paths(request.files), request.deduplicate, cancel)
            .map_err(scan_error)?;
        Ok(Vec::new())
    })
}

/// Writes stored files to disk. `request` is a UTF-8 JSON list of `[hash, destination path]`. `progress` counts files.
///
/// # Safety
/// `store` must be an open store; `request` must point to `request_len` readable bytes; `cancel` must be null or a
/// live token; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_extract(
    store: *const LpFileStore,
    request: *const u8,
    request_len: usize,
    cancel: *const LpCancel,
    progress: Option<LpProgressCallback>,
    progress_context: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let request = slice(request, request_len);
    let cancel = flag(cancel);
    let context = progress_context as usize;
    guarded(out, move || {
        let files = paths(parse(request)?);
        let report = reporter(progress, context);
        store
            .extract(&files, cancel, &report)
            .map_err(store_error)?;
        Ok(Vec::new())
    })
}

/// Reads stored files into memory. The output is, for each file in the order asked, its size (`u64`, little-endian)
/// followed by its contents.
///
/// # Safety
/// `store` must be an open store; `wanted` must point to `count` hashes; `cancel` must be null or a live token; `out`
/// must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_read(
    store: *const LpFileStore,
    wanted: *const u64,
    count: usize,
    cancel: *const LpCancel,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let wanted = hashes(wanted, count);
    let cancel = flag(cancel);
    guarded(out, move || {
        let contents = store.read(wanted, cancel).map_err(store_error)?;
        let mut output = Vec::with_capacity(contents.iter().map(|c| c.len() + 8).sum());
        for bytes in contents {
            output.extend_from_slice(&(bytes.len() as u64).to_le_bytes());
            output.extend_from_slice(&bytes);
        }
        Ok(output)
    })
}

/// Backs up files of the game folder. `request` is a UTF-8 JSON `apply::BackUpRequest`, the output a JSON
/// `apply::BackedUp`.
///
/// # Safety
/// `store` must be an open store; `request` must point to `request_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_back_up_game_files(
    store: *const LpFileStore,
    request: *const u8,
    request_len: usize,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let request = slice(request, request_len);
    guarded(out, move || {
        json(&apply::back_up(store, &parse(request)?).map_err(scan_error)?)
    })
}

/// Deletes and extracts files in the game folder. `request` is a UTF-8 JSON `apply::ApplyRequest`, the output a JSON
/// `apply::Applied`. `progress` counts the extracted and then the deleted files, a few times a second. There is no
/// cancel token: a half applied loadout is of no use.
///
/// # Safety
/// `store` must be an open store; `request` must point to `request_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_apply(
    store: *const LpFileStore,
    request: *const u8,
    request_len: usize,
    progress: Option<LpProgressCallback>,
    progress_context: *mut c_void,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let request = slice(request, request_len);
    let context = progress_context as usize;
    guarded(out, move || {
        let report = reporter(progress, context);
        json(&apply::apply(store, &parse(request)?, &report).map_err(scan_error)?)
    })
}

/// Undoes changes of the game folders in `roots`, a UTF-8 JSON list of paths, that were cut off when the app was
/// killed. Has to run before the folders are scanned.
///
/// # Safety
/// `store` must be an open store; `roots` must point to `roots_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_recover_game_folder(
    store: *const LpFileStore,
    roots: *const u8,
    roots_len: usize,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let roots = slice(roots, roots_len);
    guarded(out, move || {
        let roots: Vec<String> = parse(roots)?;
        folder_change::recover(store.folders(), &roots).map_err(scan_error)?;
        Ok(Vec::new())
    })
}

/// Deletes folders of the game that hold no known file any more. `request` is a UTF-8 JSON `apply::TidyRequest`.
///
/// # Safety
/// `request` must point to `request_len` readable bytes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_game_folder_tidy(
    request: *const u8,
    request_len: usize,
    out: *mut LpBuffer,
) -> i32 {
    let request = slice(request, request_len);
    guarded(out, move || {
        apply::tidy(&parse(request)?).map_err(scan_error)?;
        Ok(Vec::new())
    })
}

/// Deletes every stored file that isn't one of the `count` hashes at `used`. The output is a JSON
/// `file_store::Collected`.
///
/// # Safety
/// `store` must be an open store; `used` must point to `count` hashes; `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_collect(
    store: *const LpFileStore,
    used: *const u64,
    count: usize,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    let used = hashes(used, count);
    guarded(out, move || {
        let used: HashSet<u64> = used.iter().copied().collect();
        json(&store.collect(&used).map_err(scan_error)?)
    })
}

/// Opens a stored file for reading at any position; writes its handle to `out_stream` and its size to `out_size`.
///
/// # Safety
/// `store` must be an open store; `out_stream`, `out_size` and `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_stream_open(
    store: *const LpFileStore,
    hash: u64,
    out_stream: *mut *mut LpFileStream,
    out_size: *mut u64,
    out: *mut LpBuffer,
) -> i32 {
    let store = &(*store).store;
    guarded(out, move || {
        let stream = store.stream(hash).map_err(store_error)?;
        *out_size = stream.size();
        *out_stream = Box::into_raw(Box::new(LpFileStream { stream }));
        Ok(Vec::new())
    })
}

/// Reads up to `len` bytes from `position` into `buffer` and writes how many to `out_read`; fewer than `len` only at
/// the end of the file.
///
/// # Safety
/// `stream` must be an open stream that no other call is using; `buffer` must point to `len` writable bytes;
/// `out_read` and `out` must be writable.
#[no_mangle]
pub unsafe extern "C" fn lp_store_stream_read(
    stream: *mut LpFileStream,
    position: u64,
    buffer: *mut u8,
    len: usize,
    out_read: *mut usize,
    out: *mut LpBuffer,
) -> i32 {
    let stream = &mut (*stream).stream;
    guarded(out, move || {
        let buffer = if len == 0 {
            &mut []
        } else {
            std::slice::from_raw_parts_mut(buffer, len)
        };
        *out_read = stream.read_at(position, buffer).map_err(scan_error)?;
        Ok(Vec::new())
    })
}

/// Closes a stream.
///
/// # Safety
/// `stream` must come from [`lp_store_stream_open`], must not be in use, and must not be closed twice.
#[no_mangle]
pub unsafe extern "C" fn lp_store_stream_close(stream: *mut LpFileStream) {
    if !stream.is_null() {
        drop(Box::from_raw(stream));
    }
}
