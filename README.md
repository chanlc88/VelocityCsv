<p align="center">
  <img src="src/VelocityCsv.App/Assets/VelocityCsvLogo.png" width="128" height="128" alt="VelocityCSV Logo" />
</p>

# VelocityCSV

A high-performance, 100% self-contained 64-bit Windows CSV/TSV editor engineered for **multi-gigabyte (10 GB+, 100M+ row)** files with zero external runtime dependencies.

## Distribution Artifacts (`dist/`)

- **`dist\installer\VelocityCsv-Setup.exe`** — Standalone Windows GUI installer (requires no `.NET` runtime, no WebView2, and no Administrator elevation). Installs to `%LOCALAPPDATA%\Programs\VelocityCsv`, creates Desktop & Start Menu shortcuts, registers `"Edit with VelocityCSV"` in Windows Explorer for `.csv`/`.tsv` files, and adds an uninstaller entry to **Windows Settings → Installed Apps**.
  - Supports silent install (`VelocityCsv-Setup.exe --silent`) and silent uninstall (`Uninstall-VelocityCsv.exe --uninstall --silent`).
- **`dist\portable\VelocityCsv.exe`** — Single-file portable Windows executable. Copy to any 64-bit Windows 10/11 PC and run directly.

## Architecture Highlights

1. **64-Bit Memory-Mapped I/O (`MappedFileSource`)**
   - Maps multi-GB files directly via Win32 `CreateFileMapping` / `MemoryMappedFile` using raw 64-bit pointer windowing (`byte*` + chunked `ReadOnlySpan<byte>`), avoiding .NET's 2 GB `Span<T>` index limit and avoiding loading the file into RAM.
2. **SIMD Sparse Row-Offset Index (`SparseRowIndex`)**
   - Scans raw bytes with hardware AVX2/SIMD `SearchValues<byte>` (`\n` and `"`) while respecting RFC 4180 quoted multiline fields and recovering safely from malformed unclosed quotes.
   - Records one 64-bit byte offset every 256 rows (~3.1 MB RAM per 100 million rows) with a 16-block LRU cache for `O(1)` viewport rendering.
   - Indexes the first 12 MB synchronously for instant `< 25 ms` viewport rendering while streaming the rest of a multi-GB file in the background.
3. **Row Piece-Table & Sparse Cell Overlay (`CsvDocument`)**
   - Row insertions and deletions split lightweight `[PhysicalStart, Count]` segments in microseconds without rewriting data.
   - Column insertions/deletions remap column descriptors in `O(1)` metadata time.
   - Full multi-step **Undo / Redo** (`Ctrl+Z` / `Ctrl+Y`).
   - **Block-Copy Atomic Save**: Untouched physical row spans are copied byte-for-byte directly from the memory map to a temporary file at raw SSD write speed before atomically replacing the target file.
4. **Zero-Allocation Multi-Core Search & Regex Replace (`CsvSearchEngine`)**
   - Decodes unmodified rows into thread-local `ArrayPool<char>` buffers and matches directly against `ReadOnlySpan<char>` across all CPU cores (`Parallel.For`), avoiding heap string allocations on non-matching cells.
   - Supports **Plain Text** and **.NET Regular Expressions** (`NonBacktracking` linear-time engine with automatic fallback for lookarounds/backreferences), capture group replacements (`$1`, `$2`, `${name}`), case sensitivity, whole-cell matching, column-scoped search/replace, and live active-cell preview.
   - Up to 500,000 cell replacements are stored in the instant undoable overlay; larger multi-million-row replacements automatically stream to a temporary disk swap backing file so memory usage stays strictly bounded.
5. **Custom Direct2D/WPF 64-Bit Virtualized Grid (`VirtualizedCsvGrid`)**
   - Custom `FrameworkElement` rendering only visible cells per frame via `DrawingContext` with `double`-range scrolling (`0 .. DataRowCount`), inline editing (`F2` / `Enter` / direct typing / `Alt+Enter` multiline), formula inspector bar, Excel-compatible TSV/CSV clipboard `Ctrl+C` / `Ctrl+V`, and drag-to-resize / double-click auto-fit columns.

## Building From Source

```powershell
# Run automated tests + 1.5M-row benchmark and produce self-contained single-file executables:
.\build-release.ps1
```
