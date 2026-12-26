<div align="center">

<img src="docs/banner.png" alt="GeneralZip">

# GeneralZip

**A cross-format, encryption-capable (SM4/Guomi included), event-driven compression library for .NET**

[![CI](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/ci.yml/badge.svg)](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/ci.yml)
[![Release](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/release.yml/badge.svg)](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0-blueviolet)](https://learn.microsoft.com/dotnet/standard/net-standard)

[**English**](README.md) | [中文](README.zh-CN.md)

</div>

---

## Why GeneralZip?

- **One API, many formats** — ZIP, 7z, RAR, TAR, GZ, BZ2, XZ, Zstd, LZ4, Brotli, CPIO, ISO9660 (read) and CAB (read) with automatic magic-byte detection. No more "which library do I need for this file?"
- **Encryption done right** — WinZip AES for universal interop, **SM4-GM** (Chinese national cryptography) as a documented custom ZIP extension, and an **SM2-GM envelope** (per-entry data keys sealed with SM2 public-key encryption — public-key recipients, no shared passwords). All behind one `EncryptionAlgorithm` switch, with a pluggable KDF registry.
- **Built for apps, not just scripts** — full event system (progress, interactive password prompts, overwrite decisions, error policies), `CancellationToken` everywhere, `IProgress<T>` support, parallel compress/extract, `IAsyncEnumerable` entry enumeration.
- **Zero third-party NuGet dependencies in the core** — SM3/SM4, SM2 encryption and key handling, and the TAR/CPIO containers are C# implementations validated against GB/T standard test vectors. SM2 private-key decryption uses the RustCrypto constant-time implementation in the native core, which is required to read SM2-GM archives; the native codecs (7z/bzip2/xz/zstd/lz4/brotli) are otherwise optional.

## Installation

```
dotnet add package GeneralZip
```

Targets `netstandard2.0` and `net8.0`.

> One package, everything included. The library bundles prebuilt Rust native cores for
> win-x64, linux-x64, linux-musl-x64, osx-x64 and osx-arm64; they are detected and loaded
> automatically on first use — no initialization call needed. If the core is missing for
> your platform, 7z/RAR and the native codecs degrade gracefully; everything else keeps
> working.

## Windows Installer & Context Menu

`GeneralZip.Shell` adds a GUI desktop integration for Windows: after installation,
right-click any file or folder and open the "GeneralZip" submenu (classic menu; on
Windows 11 it lives under "Show more options") to compress or extract. The submenu is
built at run time inside Explorer by `generalzip_shellext.dll`, a COM shell extension
written in Rust (`IShellExtInit` + `IContextMenu`, the same model 7-Zip uses): archives
get the extract entries, other files / folders get the compress entry, and a multi-selection
only gets extract entries when every selected item is an archive. Clicking an entry
launches `GeneralZip.Shell.exe` from the same directory (`--compress` / `--extract` / `--browse`).

- **添加到压缩包 (Add to archive)** — 7-Zip style dialog (format / level / method /
  threads / volume / append mode / delete-source-after / password encryption), then a
  cancellable progress window.
- **解压到当前文件夹 / 解压到同名文件夹 (Extract here / to named folder)** — direct
  actions; encrypted archives prompt for a password, conflicting targets raise an
  overwrite dialog (Yes / No / Yes to all / No to all / Cancel).
- **解压文件 (Extract files)** — dialog-driven extraction (destination, overwrite
  policy, preset password).
- **查看压缩包 (Browse archive)** — entry-list window (name / size / compressed /
  mtime / encryption badge); tick any entries and extract them to a chosen folder.
- Multi-select of files and archives is passed in one invocation
  (`IDataObject::CF_HDROP`).

Build the installer with one command:

```
powershell -ExecutionPolicy Bypass -File installer\make-installer.ps1
```

The script checks the native core, builds the shell extension
(`native/generalzip-shellext`), publishes the Shell as a self-contained single file,
copies both native DLLs into `installer\publish` and compiles
`installer\GeneralZip.nsi` with NSIS. NSIS 3.13 is bootstrapped into
`installer\tools\nsis` on first use (download verified by SHA-256; pass `-NsisPath`
to use an existing makensis), producing
`installer\output\GeneralZip-Setup-<version>.exe`.

The wizard follows the mainstream installer shape — welcome → license agreement →
install location → install → finish — and switches with the Windows display language
(English and Simplified Chinese; other Chinese variants fall back to Simplified
Chinese). The license page carries a bilingual agreement based on the MIT license
(`installer/license/`), the exe embeds version information, and the app registers
under "Programs and Features" (display name / publisher / icon / estimated size /
uninstall entry / install date). Running `GeneralZip.Shell.exe` windows are closed
before installing, and a 64-bit Windows 10+ check guards the system requirements.

Silent install / uninstall: `GeneralZip-Setup-<version>.exe /S` and
`"C:\Program Files\GeneralZip\Uninstall.exe" /S`. Custom install directory (must be
the last argument, unquoted even with spaces): `GeneralZip-Setup-<version>.exe /S /D=C:\my tools`.

Context-menu registration / cleanup is written directly to the registry just like
7-Zip does (CLSID / Approved / the three `ContextMenuHandlers` under `*`, `Directory`
and `Folder`) — the installer is a 32-bit process and cannot `RegDLL` the x64
extension. Explorer keeps the DLL mapped once it has built a menu, so an upgrade
first renames the in-use file to `generalzip_shellext.N.old` before laying down the new
one, and the uninstaller moves a still-mapped DLL to `%TEMP%`. The Release pipeline
(tag pushes) builds the Setup exe from the release win-x64 core and attaches it to
the GitHub Release alongside the NuGet package; CI additionally round-trips a silent
install / uninstall on a clean runner.

## Quick Start

### Compress / extract in one line

```csharp
using GeneralZip;

// Directory → archive (format is chosen by the file extension)
await GeneralZip.CompressAsync(@"C:\data", @"D:\backup.zip");

// Archive → directory
var result = await GeneralZip.ExtractAsync(@"D:\backup.zip", @"D:\restore");
Console.WriteLine($"Extracted {result.ProcessedCount} entries, {result.FailedCount} failed");
```

### Encrypted archives

```csharp
using GeneralZip;
using GeneralZip.Abstractions;

// Write: SM4-GM (Chinese national crypto) — see docs/CRYPTO-SPEC.md
await GeneralZip.CompressAsync(@"C:\data", @"D:\backup.zip", o =>
{
    o.Level = CompressionLevelChoice.Optimal;
    o.EncryptionAlgorithm = "SM4-GM";          // or "WinZipAES256" for universal interop
    o.Password = password;                     // get it from your secret store, never hard-code
    o.KdfIterations = 10_000;                  // SM3-PBKDF2 rounds
});

// Read: wrong passwords fail fast (per-entry verifier), no silent corruption
using var reader = GeneralZipReader.Open(@"D:\backup.zip", o => o.Password = password);
var entry = reader.Entries[0];
using var stream = reader.OpenEntryStream(entry);   // lazy decrypt + decompress stream
```

### Streaming API with events

```csharp
using GeneralZip;
using GeneralZip.Abstractions;

// Create an archive with progress reporting
using var writer = GeneralZipWriter.CreateNew(@"D:\photos.zip", o =>
{
    o.Level = CompressionLevelChoice.SmallestSize;
    o.Progress = new Progress<ArchiveProgress>(p =>
        Console.Write($"\r{p.Percent:F0}% {p.CurrentEntry}"));
});
writer.AddFile(@"C:\a.pdf", "docs/a.pdf");
await writer.AddDirectoryAsync(@"C:\photos", "photos");
await writer.FinishAsync();     // auto-finalized on Dispose too
```

```csharp
// Extract with interactive password, overwrite and error handling
using var reader = GeneralZipReader.Open(archivePath, configure: null, r =>
{
    // For whole-archive formats (e.g. 7z header encryption) subscribe here —
    // the password may be needed during Open itself.
    r.PasswordRequired += (_, e) =>
    {
        e.Password = PromptPassword(e.EntryName, e.Attempt);   // your UI logic
        if (e.Attempt >= 3) e.Cancel = true;                   // give up after 3 tries
    };
    r.OverallProgress += (_, p) => UpdateProgressBar(p.Percent, p.Eta);
});

var result = reader.ExtractToDirectory(@"D:\out", new ExtractionOptions
{
    OverwritePolicy = OverwritePolicy.Ask,      // raises reader.OverwriteQuery
    ErrorPolicy = ErrorPolicy.RaiseEvent,       // raises reader.ErrorReport (retry/skip/abort)
    Filter = e => e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase),
});
```

### High-level operations

```csharp
// Append to an existing archive (read→rewrite; encrypted archives keep their algorithm)
await GeneralZip.AppendAsync("backup.zip", @"C:\new-files");

// Remove entries by exact name
await GeneralZip.RemoveAsync("backup.zip", new[] { "junk.txt" });

// Cross-format conversion (target format from extension)
await GeneralZip.ConvertAsync("old.zip", "new.7z");

// Stream → archive stream and back (no disk involved)
await GeneralZip.CompressAsync(sourceStream, output, "ZIP", "data.bin");

// Parallel extraction & compression (entry-level sharding)
GeneralZip.Extract("huge.zip", "out", extraction: new ExtractionOptions { MaxDegreeOfParallelism = 4 });

// Glob include/exclude filters
GeneralZip.Extract("logs.zip", "out", extraction: new ExtractionOptions
{
    IncludePatterns = new[] { "**/*.log" },
    ExcludePatterns = new[] { "**/*.tmp" },
});

// Symbolic links & Unix permissions (ZIP/TAR)
writer.AddSymlink("latest.log", "logs/2026.log");
GeneralZip.Extract("pkg.tar", "out", extraction: new ExtractionOptions
{
    SymlinkPolicy = SymlinkPolicy.Preserve,
    PreserveUnixAttributes = true,
});
```

### Integrity testing

```csharp
// Works without a password for plain archives; supply one for encrypted archives
using var testReader = GeneralZipReader.Open(path, o => o.Password = password);
var test = testReader.TestAll();
Console.WriteLine(test.Success ? "OK" : $"{test.FailedCount} entries failed");
```

### Format detection & extensibility

```csharp
var info = GeneralZip.DetectFormat(mysteryFile);    // magic bytes first, extension fallback
Console.WriteLine(info?.Name);                      // "ZIP", "7Z", "TAR.GZ", ...

// Register a custom format or encryption algorithm
GeneralZip.Registry.Register(new MyArchiveFormat());
GeneralZip.Encryption.Register(new MyEncryptionProvider());
```

## Format & Encryption Matrix

| Format | Read | Write | Encrypted Read | Encrypted Write |
|---|:---:|:---:|:---:|:---:|
| ZIP (Store/Deflate/**BZip2/Zstd/LZMA**/Zip64) | ✓ | ✓ | ZipCrypto / WinZip AES / **SM4-GM** / **SM2-GM** | ✓ |
| 7z (read: LZMA/LZMA2/PPMd/BZip2/Deflate + BCJ2/BCJ×9/Delta filters; write: LZMA/LZMA2) | ✓ | ✓ | AES-256 | AES-256 |
| RAR4/RAR5 | ✓ | — (proprietary) | ✓ password | — |
| TAR / TAR.GZ / TAR.BZ2 | ✓ | ✓ | — | — |
| GZ | ✓ (.NET built-in) | ✓ (.NET built-in) | — | — |
| BZ2 / XZ / ZSTD / LZ4 / BROTLI | ✓ (native core) | ✓ (native core) | — | — |
| CPIO (newc/odc/binary) | ✓ | ✓ (newc) | — | — |
| ISO9660 (+Joliet/Rock Ridge) | ✓ | — (read-only) | — | — |
| CAB | ✓ (NONE/MSZIP/LZX) | — (read-only) | — | — |

> 7z/RAR and BZ2/XZ/ZSTD/LZ4/BROTLI are provided by the **Rust native core** (all pure-Rust crates);
> 7z reading is based on sevenz-rust2 0.27 (interop-verified against real py7zr/7-Zip archives incl.
> BCJ2 filters, solid, multi-block and non-ASCII names; Deflate64 and zstd-in-7z are rejected
> explicitly — 7-Zip itself never produces the latter),
> streamed through a callback FFI with no temp files. When the core is missing, the library degrades
> gracefully: ZIP/TAR/CPIO/GZ (pure managed) and all ZIP-family encryption are unaffected.
> ZIP entries can use BZip2/Zstd/LZMA compression methods (interop with 7-Zip/Info-ZIP archives).

**Why some cells are "—":**

- **RAR write** — the RAR compression algorithm is proprietary; the published unrar license
  explicitly forbids reimplementing the compressor, and WinRAR is the only tool that can
  produce RAR archives (the same reason 7-Zip, libarchive, etc. are read-only). Reading,
  including password-protected archives, is fully supported via the native core.
- **Encryption columns for TAR / GZ / BZ2 / XZ / ZSTD / LZ4** — these format specifications
  contain no encryption mechanism at all: TAR is a plain header + data container, and the
  single-file codecs have nowhere to carry KDF parameters, IVs, or authentication tags.
  Encrypt at the application layer (encrypt-then-compress), or use ZIP with WinZip AES / SM4-GM.
- **SM4-GM is ZIP-only by design** — ZIP's extra-field mechanism is officially extensible,
  so the SM4-GM container is fully documented in [docs/CRYPTO-SPEC.md](docs/CRYPTO-SPEC.md)
  for third-party interop. Injecting custom crypto into standardized containers such as 7z
  would produce archives no other tool can open.
- **ZipCrypto write is disabled by default** (legacy 56-bit cipher); it must be opted into
  explicitly. Prefer WinZip AES (universal) or SM4-GM (national cryptography compliance).
- **7z encryption is password-driven**: setting `Password` alone selects content AES-256
  (there is no algorithm id to pick). Header (filename) encryption is controlled by
  `ArchiveWriteOptions.EncryptSevenZipHeader` (default `true`). 7z writing streams each entry
  straight into the native encoder (no mirror staging directory) and single-entry reads stream
  out without per-entry temp files.

## Building from Source

```powershell
.\build\build.ps1              # Rust native core + managed build + all tests
.\build\build.ps1 -SkipNative  # managed only (7z/RAR and the native codecs unavailable)
```

Prerequisites:
- .NET SDK 8.0+
- Rust (native core only) — GNU toolchain on Windows:
  ```powershell
  rustup-init.exe -y --default-toolchain stable-x86_64-pc-windows-gnu --profile minimal
  ```
- RAR support (`rar` cargo feature): requires a C++ toolchain (MSVC on Windows; unavailable on GNU), off by default;
  the release pipeline enables it on win-x64/linux-x64/linux-arm64/osx-x64/osx-arm64
  (linux-musl-x64, win-arm64 and win-x86 degrade gracefully; see below)

### Deploying the native core manually

Place `generalzip_native.dll/.so/.dylib` in one of:
1. the application directory,
2. `runtimes/<RID>/native/` under the app directory,
3. any path referenced by the `GENERALZIP_NATIVE` environment variable,

The core is picked up automatically the first time you use the library — no
initialization call is needed.

## Sample Files

[samples/fixtures/](samples/fixtures/README.md) ships sample archives for **every supported format**
(10 plaintext + 4 encrypted variants) with the public demo password and plaintext SHA-256 checksums.
These are also cross-version compatibility anchors verified by the test suite.

## Benchmarks

Throughput numbers for all formats (including per-algorithm encryption overhead), measured by
[samples/GeneralZip.Bench](samples/GeneralZip.Bench/Program.cs): [docs/BENCHMARKS.md](docs/BENCHMARKS.md).

## Documentation

| Document | Content |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Layered architecture, interface contracts, event protocol, Rust FFI design (Chinese) |
| [docs/CRYPTO-SPEC.md](docs/CRYPTO-SPEC.md) | Binary spec of the SM4-GM encrypted ZIP container for third-party interop (Chinese) |
| [docs/BENCHMARKS.md](docs/BENCHMARKS.md) | Full-format performance data (Chinese) |
| [samples/](samples/) | Runnable samples: basic usage, events, benchmarks, fixture generator |
| [fuzz/](fuzz/) | Read-path fuzzing: SharpFuzz/AFL++ deep campaigns + CI mutation fuzz (nightly) + robustness regression |

## Project Layout

```
src/GeneralZip/           Library (managed core + bundled Rust native core bindings)
src/GeneralZip.Cli/       gz command line (dotnet tool: `dotnet tool install GeneralZip.Cli`)
src/GeneralZip.Shell/     Windows context-menu GUI (Avalonia): compress/extract dialogs + progress window
installer/                Windows NSIS installer (bilingual license page) + one-shot build script, incl. context-menu hooks
native/generalzip-native/ Rust cdylib: 7z/bzip2/xz/zstd/lz4/brotli codecs (C ABI, streaming)
native/dlltool-shim-rs/   Build helper for windows-gnu raw-dylib imports
native/generalzip-shellext/ Rust cdylib: Explorer context-menu COM extension (IShellExtInit + IContextMenu)
tests/                    207 managed tests + 53 native integration tests: standard vectors, interop
                          oracle, events, fixtures, robustness, format edge cases
samples/                  Samples + sample archives (fixtures + third-party interop anchors)
fuzz/                     Read-path fuzzing harness (SharpFuzz + deterministic mutation mode)
build/                    One-shot build script
```

## Known Limitations

- RAR is **read-only** — the compression algorithm is proprietary; no compliant implementation can create RAR archives.
  Release cores enable RAR reading on win-x64/linux-x64/linux-arm64/osx-x64/osx-arm64
  (linux-musl-x64 and win-arm64 lack a C++ toolchain and degrade; win-x86 degrades due to
  an unrar crate 32-bit Windows cdecl/stdcall mismatch; capability-negotiated).
  The release pipeline smoke-tests RAR reading against the actual published artifact.
- 7z archives cannot be appended in place; Append/Convert use read→rewrite semantics (producing a whole new archive).
- SM4-GM / SM2-GM are custom specifications (ZIP has no official SM standards); interop is limited to this library and third parties implementing the same specs (see `docs/CRYPTO-SPEC.md`).
- BZ2/XZ/ZSTD/LZ4/BROTLI require the native core; GZip is always available (pure managed).
- The mainstream native encode path (`gzp_codec_crun` → the `stream.rs` streaming encoder) is a
  **streaming, zero-temp-file** transcode; only the legacy whole-file API (`gzp_codec_compress`)
  is a one-shot in-memory implementation.
- ISO9660 and CAB are read-only. CAB read support covers NONE (stored), MSZIP and LZX
  compressed folders; Quantum is rejected with a clear `UnsupportedFormatException`.
- Append/Remove/Convert rewrite the archive: original entry encryption parameters (salt/IV) are regenerated, but the algorithm is preserved automatically. Split ZIP archives can be rewritten in place (the source volume size is reused) and mixed-algorithm archives keep each entry's own algorithm, including plaintext entries.
- CPIO writing supports the newc/odc/portable-binary variants (`ArchiveWriteOptions.CpioVariant`); reading accepts all four layouts.
- SM3/SM4/SM2 are in-house implementations without a third-party cryptographic audit. The managed SM2 path now blinds the scalar but is still not strictly constant-time; compliance/evaluation scenarios should rely on the native-core RustCrypto SM2 decryption path (see `docs/CRYPTO-SPEC.md` §12).

## Contributing & License

Issues and PRs are welcome. Please run `build\build.ps1` and make sure all tests pass before submitting.

Released under the [MIT License](LICENSE).

<div align="right">

[**English**](README.md) | [中文](README.zh-CN.md)

</div>
