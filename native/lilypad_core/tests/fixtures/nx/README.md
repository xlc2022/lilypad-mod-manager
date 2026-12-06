# Nx test archives

`zstd.nx` and `lz4.nx` were written by `NexusMods.Archives.Nx` 0.6.4 (the version the app uses) with block size
4096, chunk size 16384, and the solid and chunked algorithm set to zstd or LZ4. Files:

| Path | Contents | Size |
| --- | --- | --- |
| `a.txt`, `dir/b.txt`, `chunked-text.txt` | byte `i` is `'a' + (i * 7 % 13)` | 100, 3000, 50001 |
| `noise.bin`, `chunked-noise.bin` | `new Random(7)` bytes (incompressible, stored as copy) | 700, 40000 |

The .NET parity tests (`NxFileStoreNativeTests`) cover archives made at test time; these fixed files keep the Rust
reader honest without .NET.
