<p align="center">
  <img src="src/VelocityCsv.App/Assets/VelocityCsvLogo.png" width="128" height="128" alt="VelocityCSV Logo" />
</p>

# VelocityCSV

A high-performance, 100% self-contained 64-bit **Windows & macOS** CSV/TSV editor engineered for **multi-gigabyte (10 GB+, 100M+ row)** files with zero external runtime dependencies.

## Downloads ([GitHub Releases](https://github.com/chanlc88/VelocityCsv/releases))

### Windows (Windows 10 / 11 x64)
- **`VelocityCsv-Setup.exe`** — Standalone Windows GUI installer (requires no `.NET` runtime, no WebView2, and no Administrator elevation). Installs to `%LOCALAPPDATA%\Programs\VelocityCsv`, creates Desktop & Start Menu shortcuts, registers `"Edit with VelocityCSV"` in Windows Explorer for `.csv`/`.tsv` files, and registers an uninstaller in **Windows Settings → Installed Apps**.
- **`VelocityCsv.exe`** — Single-file portable Windows executable.

### macOS (Apple Silicon `M1`–`M4` & Intel)
- **`VelocityCSV-macOS-arm64.dmg`** — Self-contained Apple Silicon macOS disk image. Open and drag **VelocityCSV** into **Applications**.
- **`VelocityCSV-macOS-x64.dmg`** — Self-contained Intel macOS disk image.
- *(Team Gatekeeper tip: On first launch after downloading a `.dmg` from a browser, Right-Click `VelocityCSV.app` → **Open** or run `xattr -cr /Applications/VelocityCSV.app` once. Future updates installed via **Help → Check for Updates...** use the `.app.zip` bundle and bypass browser quarantine automatically.)*

## Repository Structure

```text
VelocityCsv/
├── src/
│   ├── VelocityCsv.Core/       # Shared cross-platform engine (mmap, SIMD row index, piece-table, multi-core Regex, updater)
│   ├── VelocityCsv.App/        # Native Windows desktop app & built-in installer (WPF, win-x64)
│   └── VelocityCsv.Mac/        # Native macOS desktop app & .app bundle self-updater (Avalonia UI, osx-arm64 & osx-x64)
├── tests/
│   └── VelocityCsv.Tests/      # Cross-platform unit test & 1.5M-row benchmark suite
├── scripts/
│   └── package-macos.sh        # Builds Retina .icns, VelocityCSV.app, ad-hoc signature, .app.zip, and .dmg
├── build-release.ps1           # Windows automated test + single-file publish script
└── .github/workflows/
    └── release.yml             # Parallel Windows + macOS CI build & unified GitHub Release publisher
```

## Architecture Highlights

1. **64-Bit Memory-Mapped I/O (`MappedFileSource`)**
   - Maps multi-GB files directly via Win32 `CreateFileMapping` on Windows and POSIX `mmap()` on macOS using raw 64-bit pointer windowing (`byte*` + chunked `ReadOnlySpan<byte>`), avoiding 2 GB `Span<T>` limits and avoiding loading the file into RAM.
2. **SIMD Sparse Row-Offset Index (`SparseRowIndex`)**
   - Scans raw bytes with hardware SIMD `SearchValues<byte>` (AVX2 on x64, ARM64 NEON on Apple Silicon) while respecting RFC 4180 quoted multiline fields.
   - Records one 64-bit byte offset every 256 rows (~3.1 MB RAM per 100 million rows) with a 16-block LRU cache for `O(1)` viewport rendering.
3. **Row Piece-Table & Wire-Speed Block-Copy Save (`CsvDocument`)**
   - Instant `O(log N)` row insert/delete, `O(1)` column insert/delete/rename, multi-level Undo/Redo, and atomic block-copy saving.
4. **Zero-Allocation Multi-Core Search & Regex Replace (`CsvSearchEngine`)**
   - Matches directly against `ReadOnlySpan<char>` across all CPU cores with `.NET` Regex support, capture-group replacements (`$1`, `$2`, `${name}`), column scoping, live preview, and automatic disk-swap streaming for multi-million-cell edits.
5. **Built-in Cross-Platform Auto-Updater (`AppUpdateChecker`)**
   - Checks GitHub Releases automatically, selects the matching OS & CPU architecture payload (`VelocityCsv.exe`, `VelocityCSV-macOS-arm64.app.zip`, or `VelocityCSV-macOS-x64.app.zip`), verifies payload size & header signature, and upgrades in place.
