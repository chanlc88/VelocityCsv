using System.Diagnostics;
using System.Text;
using VelocityCsv.Core;

namespace VelocityCsv.Tests;

public static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.WriteLine("=== VelocityCSV Automated Test & Benchmark Suite ===");
        string tempDir = Path.Combine(Path.GetTempPath(), $"velocity_csv_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await RunTest("RFC 4180 Quotes, Escapes, Multiline & Trailing Empty Fields", () => TestRfc4180Parsing(tempDir));
            await RunTest("Delimiter & UTF-16 Encoding Auto-Detection", () => TestDialectAndUtf16(tempDir));
            await RunTest("Sparse Row Index Checkpoints, Piece-Table Edits & Undo/Redo", () => TestPieceTableAndUndoRedo(tempDir));
            await RunTest("Plain Text & Regex Search/Replace (Capture Groups, Lookahead, Scope)", () => TestSearchAndRegexReplace(tempDir));
            await RunTest("Atomic In-Place Streaming Save & EOF Boundary Safety", () => TestAtomicStreamingSave(tempDir));
            await RunTest("Heuristic Encoding Detection (Windows-1252, BOM-less UTF-16) & Conversion", () => TestEncodingDetectionAndConversion(tempDir));
            await RunTest("Column Drag-Reorder & Multi-Step Undo/Redo History Stack Jumps", () => TestColumnReorderAndHistoryStack(tempDir));
            await RunTest("Multi-Column Filtering & Multi-Column Numeric/Date/Text Sorting", () => TestFilteringAndMultiColumnSort(tempDir));
            await RunTest("GitHub Release Update Version & Asset JSON Parser", TestAppUpdateChecker);
            await RunTest("1,500,000-Row Stress Test & Multi-Core Regex Benchmark", () => TestLargeFileBenchmark(tempDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTest(string name, Func<Task> body)
    {
        Console.Write($"[TEST] {name} ... ");
        try
        {
            var sw = Stopwatch.StartNew();
            await body();
            sw.Stop();
            _passed++;
            Console.WriteLine($"PASS ({sw.Elapsed.TotalMilliseconds:F0} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL\n  {ex}");
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string context = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"Assertion failed ({context}): expected '{expected}', got '{actual}'.");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private static Task TestRfc4180Parsing(string dir)
    {
        string path = Path.Combine(dir, "rfc4180.csv");
        string content =
            "id,title,notes,trailing\r\n" +
            "1,\"Hello, World\",\"Quote \"\"inside\"\" text\",\r\n" +
            "2,\"Multiline\r\nCell Value\",\"Plain\",end\r\n";

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        using var doc = CsvDocument.Open(path);
        AssertEqual(2L, doc.DataRowCount, "DataRowCount");
        AssertEqual(4, doc.ColumnCount, "ColumnCount");
        AssertEqual("title", doc.GetColumnHeader(1), "Header 1");

        AssertEqual("Hello, World", doc.GetCell(0, 1), "Quoted comma");
        AssertEqual("Quote \"inside\" text", doc.GetCell(0, 2), "Escaped double quotes");
        AssertEqual("", doc.GetCell(0, 3), "Trailing empty field");
        AssertEqual("Multiline\r\nCell Value", doc.GetCell(1, 1), "Multiline cell");
        AssertEqual("end", doc.GetCell(1, 3), "Row 1 last col");
        return Task.CompletedTask;
    }

    private static Task TestDialectAndUtf16(string dir)
    {
        // Semicolon file
        string semiPath = Path.Combine(dir, "semi.csv");
        File.WriteAllText(semiPath, "a;b;c\n10;\"20,5\";30\n40;50;60\n");
        using (var semiDoc = CsvDocument.Open(semiPath))
        {
            AssertEqual(';', semiDoc.Dialect.Delimiter, "Auto-detected semicolon");
            AssertEqual("20,5", semiDoc.GetCell(0, 1), "Semicolon cell");
        }

        // UTF-16 LE Tab-separated file (Excel Unicode Text style)
        string utf16Path = Path.Combine(dir, "excel_unicode.tsv");
        File.WriteAllText(utf16Path, "code\tcity\tprice\r\nA1\tMünchen\t19.99\r\nB2\tTokyo 東京\t42.50\r\n", Encoding.Unicode);
        using (var u16Doc = CsvDocument.Open(utf16Path))
        {
            AssertEqual('\t', u16Doc.Dialect.Delimiter, "UTF-16 TSV delimiter");
            AssertEqual(2L, u16Doc.DataRowCount, "UTF-16 row count");
            AssertEqual("München", u16Doc.GetCell(0, 1), "UTF-16 umlaut");
            AssertEqual("Tokyo 東京", u16Doc.GetCell(1, 1), "UTF-16 CJK");
        }

        return Task.CompletedTask;
    }

    private static async Task TestPieceTableAndUndoRedo(string dir)
    {
        // 1,200 rows crosses multiple 256-row SparseRowIndex checkpoints
        string path = Path.Combine(dir, "checkpoints.csv");
        var sb = new StringBuilder();
        sb.AppendLine("idx,label,score");
        for (int i = 0; i < 1200; i++)
        {
            sb.AppendLine($"{i},Item_{i},{i * 10}");
        }
        await File.WriteAllTextAsync(path, sb.ToString());

        using var doc = CsvDocument.Open(path);
        await doc.ContinueIndexingAsync();

        AssertEqual(1200L, doc.DataRowCount, "Initial 1200 rows");
        AssertEqual("Item_999", doc.GetCell(999, 1), "Checkpoint random read 999");

        // 1. Edit cell
        doc.SetCell(500, 1, "Edited_500");
        AssertEqual("Edited_500", doc.GetCell(500, 1), "After SetCell");
        AssertTrue(doc.IsDirty, "Dirty after edit");

        // 2. Insert row at 500
        doc.InsertDataRow(500, ["NEW", "Inserted_Row", "777"]);
        AssertEqual(1201L, doc.DataRowCount, "After InsertDataRow");
        AssertEqual("Inserted_Row", doc.GetCell(500, 1), "Inserted row value");
        AssertEqual("Edited_500", doc.GetCell(501, 1), "Shifted edited row");

        // 3. Delete 10 rows [100..109]
        doc.DeleteDataRows(100, 10);
        AssertEqual(1191L, doc.DataRowCount, "After DeleteDataRows");
        AssertEqual("Item_110", doc.GetCell(100, 1), "Row 100 after deleting 10");

        // 4. Insert column at index 1
        doc.InsertColumn(1, "extra_col");
        AssertEqual(4, doc.ColumnCount, "After InsertColumn");
        AssertEqual("extra_col", doc.GetColumnHeader(1), "Inserted column header");
        AssertEqual("Edited_500", doc.GetCell(491, 2), "Shifted col & row lookup");

        // Undo all 4 operations step by step
        doc.Undo(); // undo InsertColumn
        AssertEqual(3, doc.ColumnCount, "Undo InsertColumn");

        doc.Undo(); // undo DeleteDataRows
        AssertEqual(1201L, doc.DataRowCount, "Undo DeleteDataRows");

        doc.Undo(); // undo InsertDataRow
        AssertEqual(1200L, doc.DataRowCount, "Undo InsertDataRow");
        AssertEqual("Edited_500", doc.GetCell(500, 1), "Edited cell intact");

        doc.Undo(); // undo SetCell
        AssertEqual("Item_500", doc.GetCell(500, 1), "Undo SetCell back to original");
        AssertTrue(!doc.IsDirty, "Clean after full undo");

        doc.Redo();
        AssertEqual("Edited_500", doc.GetCell(500, 1), "Redo SetCell");
    }

    private static async Task TestSearchAndRegexReplace(string dir)
    {
        string path = Path.Combine(dir, "regex_test.csv");
        var sb = new StringBuilder();
        sb.AppendLine("order_id,order_date,email,backup_date");
        sb.AppendLine("ORD-100,2026-03-15,ALICE@CORP.COM,2026-03-15");
        sb.AppendLine("ORD-101,2026-07-04,bob@shop.org,2026-07-04");
        sb.AppendLine("ORD-102,2026-12-23,charlie@corp.com,2026-12-23");
        await File.WriteAllTextAsync(path, sb.ToString());

        using var doc = CsvDocument.Open(path);

        // 1. Case-insensitive regex search
        var emailOpts = new SearchOptions
        {
            SearchPattern = @"^[a-z]+@corp\.com$",
            UseRegex = true,
            MatchCase = false
        };
        AssertTrue(CsvSearchEngine.TryCompileQuery(emailOpts, out var emailQuery, out _), "Compile email regex");

        var summary = await CsvSearchEngine.FindAllAsync(doc, emailQuery!);
        AssertEqual(2L, summary.TotalMatches, "Case-insensitive regex hit count");

        // 2. Lookahead regex (exercises NonBacktracking fallback engine)
        var lookaheadOpts = new SearchOptions
        {
            SearchPattern = @"^(?=.*101)ORD-\d+$",
            UseRegex = true
        };
        AssertTrue(CsvSearchEngine.TryCompileQuery(lookaheadOpts, out var lookaheadQuery, out _), "Compile lookahead regex");
        SearchMatch? hit = await CsvSearchEngine.FindNextAsync(doc, lookaheadQuery!, new CellCoordinate(0, 0), includeStartCell: true);
        AssertTrue(hit.HasValue && hit.Value.DataRow == 1 && hit.Value.Column == 0, "Lookahead match at row 1 col 0");

        // 3. Column-scoped Regex Replace All with capture groups ($2/$3/$1) ONLY on column 1 (order_date)
        var dateReplaceOpts = new SearchOptions
        {
            SearchPattern = @"(\d{4})-(\d{2})-(\d{2})",
            ReplacementText = "$2/$3/$1",
            UseRegex = true,
            TargetColumn = 1 // order_date only; backup_date (col 3) must remain untouched!
        };
        AssertTrue(CsvSearchEngine.TryCompileQuery(dateReplaceOpts, out var dateQuery, out _), "Compile date capture regex");

        ReplaceSummary rep = await CsvSearchEngine.ReplaceAllAsync(doc, dateQuery!);
        AssertEqual(3L, rep.CellsModified, "3 date cells modified");
        AssertEqual("03/15/2026", doc.GetCell(0, 1), "Row 0 date reformatted");
        AssertEqual("12/23/2026", doc.GetCell(2, 1), "Row 2 date reformatted");
        AssertEqual("2026-03-15", doc.GetCell(0, 3), "Col 3 untouched due to TargetColumn scope");

        // Undo Replace All in one step
        doc.Undo();
        AssertEqual("2026-03-15", doc.GetCell(0, 1), "Undo Regex Replace All");
    }

    private static async Task TestAtomicStreamingSave(string dir)
    {
        // File deliberately lacks trailing newline at EOF to test fast block-copy newline stitching
        string path = Path.Combine(dir, "no_eof_newline.csv");
        await File.WriteAllTextAsync(path, "k,v\r\n1,alpha\r\n2,beta\r\n3,gamma");

        using (var doc = CsvDocument.Open(path))
        {
            doc.SetCell(1, 1, "BETA, \"UPDATED\"");
            doc.InsertDataRow(3, ["4", "delta"]);
            await doc.SaveAsync(path);

            AssertTrue(!doc.IsDirty, "Clean immediately after SaveAsync");
            AssertEqual(4L, doc.DataRowCount, "4 rows after save reload");
            AssertEqual("BETA, \"UPDATED\"", doc.GetCell(1, 1), "Edited cell persisted");
            AssertEqual("delta", doc.GetCell(3, 1), "Appended row after no-newline EOF persisted");
        }

        // Re-open fresh from disk to double-verify persisted bytes
        using (var reopened = CsvDocument.Open(path))
        {
            AssertEqual(4L, reopened.DataRowCount, "Fresh reopen row count");
            AssertEqual("alpha", reopened.GetCell(0, 1), "Row 0");
            AssertEqual("BETA, \"UPDATED\"", reopened.GetCell(1, 1), "Row 1");
            AssertEqual("gamma", reopened.GetCell(2, 1), "Row 2");
            AssertEqual("delta", reopened.GetCell(3, 1), "Row 3");
        }
    }

    private static async Task TestEncodingDetectionAndConversion(string dir)
    {
        CsvEncodingService.EnsureCodePagesRegistered();

        // 1. BOM-less Windows-1252 file containing Euro (0x80) and accented Latin chars
        string win1252Path = Path.Combine(dir, "western_ansi.csv");
        Encoding cp1252 = Encoding.GetEncoding(1252);
        await File.WriteAllBytesAsync(
            win1252Path,
            cp1252.GetBytes("item,city,price\r\nCafé Roast,München,€49.95\r\nCrème Brûlée,Zürich,€18.50\r\n"));

        using (var doc = CsvDocument.Open(win1252Path))
        {
            AssertEqual(1252, doc.Dialect.Encoding.CodePage, "Auto-detected Windows-1252");
            AssertEqual("Café Roast", doc.GetCell(0, 0), "Decoded Café");
            AssertEqual("München", doc.GetCell(0, 1), "Decoded München");
            AssertEqual("€49.95", doc.GetCell(0, 2), "Decoded Windows-1252 Euro 0x80");

            // Queue conversion to UTF-8 with BOM (undoable!)
            CsvEncodingOption utf8Bom = CsvEncodingService.SupportedEncodings.First(e => e.Id == "utf-8-bom");
            doc.SetSaveEncoding(utf8Bom);
            AssertTrue(doc.IsDirty, "Dirty after SetSaveEncoding");
            AssertTrue(doc.HasPendingEncodingConversion, "HasPendingEncodingConversion");

            // Source bytes on disk are STILL Windows-1252 before Save — verify cells still read cleanly!
            AssertEqual("Crème Brûlée", doc.GetCell(1, 0), "Still decodes CP1252 before save");

            // Test Undo/Redo of encoding change
            doc.Undo();
            AssertTrue(!doc.HasPendingEncodingConversion, "Undo encoding conversion");
            doc.Redo();
            AssertTrue(doc.HasPendingEncodingConversion, "Redo encoding conversion");

            await doc.SaveAsync(win1252Path);
            AssertEqual(65001, doc.Dialect.Encoding.CodePage, "Now UTF-8 after save");
            AssertTrue(doc.Dialect.EmitBom, "UTF-8 BOM flag active");
        }

        byte[] savedBytes = await File.ReadAllBytesAsync(win1252Path);
        AssertTrue(savedBytes.Length > 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF, "UTF-8 BOM written on disk");
        using (var reopened = CsvDocument.Open(win1252Path))
        {
            AssertEqual(65001, reopened.Dialect.Encoding.CodePage, "Reopened UTF-8");
            AssertEqual("€49.95", reopened.GetCell(0, 2), "Euro preserved across encoding conversion");
        }

        // 2. BOM-less UTF-16 LE detection via null-byte stride
        string bomlessU16Path = Path.Combine(dir, "bomless_u16le.csv");
        var u16NoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        await File.WriteAllBytesAsync(bomlessU16Path, u16NoBom.GetBytes("col1,col2,col3\r\nalpha,beta,gamma\r\n100,200,300\r\n"));
        using (var u16Doc = CsvDocument.Open(bomlessU16Path))
        {
            AssertEqual(1200, u16Doc.Dialect.Encoding.CodePage, "Auto-detected BOM-less UTF-16 LE");
            AssertEqual("beta", u16Doc.GetCell(0, 1), "Decoded BOM-less UTF-16 LE cell");
        }
    }

    private static async Task TestColumnReorderAndHistoryStack(string dir)
    {
        string path = Path.Combine(dir, "reorder.csv");
        await File.WriteAllTextAsync(path, "id,name,dept,salary\r\n1,Alice,Eng,150000\r\n2,Bob,Sales,95000\r\n");

        using (var doc = CsvDocument.Open(path))
        {
            // Step 1: Edit Alice's salary (col 3)
            doc.SetCell(0, 3, "165000");
            // Step 2: Drag 'salary' (col 3) to col 1 -> [id, salary, name, dept]
            doc.MoveColumn(3, 1);
            // Step 3: Drag 'dept' (col 3) to col 0 -> [dept, id, salary, name]
            doc.MoveColumn(3, 0);

            AssertEqual("dept", doc.GetColumnHeader(0));
            AssertEqual("id", doc.GetColumnHeader(1));
            AssertEqual("salary", doc.GetColumnHeader(2));
            AssertEqual("name", doc.GetColumnHeader(3));
            AssertEqual("165000", doc.GetCell(0, 2), "Edited cell followed moved column");

            // Verify Undo History Stack lists all 3 actions
            IReadOnlyList<UndoHistoryItem> undoStack = doc.GetUndoHistory();
            AssertEqual(3, undoStack.Count, "3 items on undo stack");

            // Multi-step jump: undo 2 steps at once!
            doc.UndoSteps(2);
            AssertEqual("id", doc.GetColumnHeader(0));
            AssertEqual("salary", doc.GetColumnHeader(3), "Back to original column layout");
            AssertEqual("165000", doc.GetCell(0, 3), "Step 1 edit still active");
            AssertEqual(2, doc.GetRedoHistory().Count, "2 items on redo stack");

            // Multi-step jump forward: redo 2 steps at once!
            doc.RedoSteps(2);
            AssertEqual("dept", doc.GetColumnHeader(0));
            AssertEqual("165000", doc.GetCell(0, 2));

            // Save reordered columns to disk and verify persistence
            await doc.SaveAsync(path);
        }

        using (var reopened = CsvDocument.Open(path))
        {
            AssertEqual("dept", reopened.GetColumnHeader(0));
            AssertEqual("salary", reopened.GetColumnHeader(2));
            AssertEqual("165000", reopened.GetCell(0, 2));
            AssertEqual("Sales", reopened.GetCell(1, 0));
        }
    }

    private static async Task TestFilteringAndMultiColumnSort(string dir)
    {
        string path = Path.Combine(dir, "sort_filter.csv");
        string csv =
            "emp_id,dept,salary,hire_date,status\r\n" +
            "E1,Eng,95000,2026-05-10,ACTIVE\r\n" +
            "E2,Sales,120000,2025-01-15,ACTIVE\r\n" +
            "E3,Eng,140000,2026-02-01,ACTIVE\r\n" +
            "E4,Eng,140000,2024-11-20,ACTIVE\r\n" +
            "E5,Eng,80000,2026-08-01,INACTIVE\r\n" +
            "E6,Sales,25000,2026-03-12,ACTIVE\r\n" +
            "E7,Eng,,2026-01-01,ACTIVE\r\n";

        await File.WriteAllTextAsync(path, csv);

        using var doc = CsvDocument.Open(path);
        var view = new CsvDataView(doc);

        // 1. Filter: status = ACTIVE and salary >= 25000 (excludes E5 INACTIVE and E7 empty salary)
        view.SetColumnFilter(4, "=ACTIVE");
        view.SetColumnFilter(2, ">= 25000");

        // 2. Multi-Column Sort:
        //    Level 1: dept Ascending (Eng before Sales)
        //    Level 2: salary Descending (Numeric: 140000 before 95000; 120000 before 25000!)
        //    Level 3: hire_date Ascending (Chronological: 2024-11-20 before 2026-02-01 on E4 vs E3 salary tie!)
        view.SetSortCriteria(
        [
            new SortCriterion(1, SortDirection.Ascending),
            new SortCriterion(2, SortDirection.Descending),
            new SortCriterion(3, SortDirection.Ascending)
        ]);

        await view.RebuildAsync();

        AssertEqual(5L, view.ViewRowCount, "5 active rows with salary >= 25000");
        AssertEqual("E4", view.GetCell(0, 0), "1st: Eng, 140k, earlier 2024 hire_date");
        AssertEqual("E3", view.GetCell(1, 0), "2nd: Eng, 140k, later 2026 hire_date");
        AssertEqual("E1", view.GetCell(2, 0), "3rd: Eng, 95k");
        AssertEqual("E2", view.GetCell(3, 0), "4th: Sales, 120k (numeric > 25k)");
        AssertEqual("E6", view.GetCell(4, 0), "5th: Sales, 25k");

        // Edit through projected view row 0 (E4 -> underlying DataRow 3) and verify underlying document updated!
        view.SetCell(0, 2, "145000");
        AssertEqual("145000", doc.GetCell(3, 2), "Projected view edit wrote to exact underlying DataRow 3 (E4)");
    }

    private static Task TestAppUpdateChecker()
    {
        AssertTrue(AppUpdateChecker.TryParseTagVersion("v1.1.0", out Version? v110) && v110 == new Version(1, 1, 0, 0), "Parse v1.1.0");
        AssertTrue(AppUpdateChecker.TryParseTagVersion("V2.0.3-rc1", out Version? v203) && v203 == new Version(2, 0, 3, 0), "Parse V2.0.3-rc1");
        AssertTrue(AppUpdateChecker.IsNewerVersion(new Version(1, 0, 0), new Version(1, 1, 0)), "1.1.0 > 1.0.0");
        AssertTrue(!AppUpdateChecker.IsNewerVersion(new Version(1, 1, 0), new Version(1, 1, 0)), "1.1.0 not > 1.1.0");
        AssertTrue(!AppUpdateChecker.IsNewerVersion(new Version(1, 2, 0), new Version(1, 1, 9)), "1.1.9 not > 1.2.0");

        const string sampleReleaseJson = """
        {
          "tag_name": "v1.2.0",
          "name": "VelocityCSV v1.2.0",
          "body": "### Fixes\n- Dark menu chrome\n- Built-in auto-updater",
          "html_url": "https://github.com/chanlc88/VelocityCsv/releases/tag/v1.2.0",
          "published_at": "2026-12-23T07:00:00Z",
          "assets": [
            {
              "name": "VelocityCsv-Setup.exe",
              "size": 64900000,
              "browser_download_url": "https://github.com/chanlc88/VelocityCsv/releases/download/v1.2.0/VelocityCsv-Setup.exe"
            },
            {
              "name": "VelocityCsv.exe",
              "size": 64900000,
              "browser_download_url": "https://github.com/chanlc88/VelocityCsv/releases/download/v1.2.0/VelocityCsv.exe"
            },
            {
              "name": "VelocityCSV-macOS-arm64.dmg",
              "size": 58000000,
              "browser_download_url": "https://github.com/chanlc88/VelocityCsv/releases/download/v1.2.0/VelocityCSV-macOS-arm64.dmg"
            },
            {
              "name": "VelocityCSV-macOS-arm64.app.zip",
              "size": 56500000,
              "browser_download_url": "https://github.com/chanlc88/VelocityCsv/releases/download/v1.2.0/VelocityCSV-macOS-arm64.app.zip"
            },
            {
              "name": "VelocityCSV-macOS-x64.app.zip",
              "size": 59200000,
              "browser_download_url": "https://github.com/chanlc88/VelocityCsv/releases/download/v1.2.0/VelocityCSV-macOS-x64.app.zip"
            }
          ]
        }
        """;

        AssertTrue(AppUpdateChecker.TryParseGitHubReleaseJson(sampleReleaseJson, out ReleaseUpdateInfo? info, out string? err, UpdatePlatformTarget.WindowsX64) && info != null,
            $"Parse GitHub release JSON Windows ({err})");
        AssertEqual("v1.2.0", info!.TagName, "TagName");
        AssertEqual("VelocityCsv.exe", info.AssetFileName, "Preferred Windows VelocityCsv.exe asset");
        AssertEqual(64900000L, info.AssetSizeBytes, "Windows AssetSizeBytes");
        AssertTrue(AppUpdateChecker.IsNewerVersion(new Version(1, 1, 0), info.ParsedVersion), "v1.2.0 newer than v1.1.0");

        AssertTrue(AppUpdateChecker.TryParseGitHubReleaseJson(sampleReleaseJson, out ReleaseUpdateInfo? macArm, out _, UpdatePlatformTarget.MacOsArm64) && macArm != null,
            "Parse macOS arm64 asset");
        AssertEqual("VelocityCSV-macOS-arm64.app.zip", macArm!.AssetFileName, "Preferred macOS arm64 asset");

        AssertTrue(AppUpdateChecker.TryParseGitHubReleaseJson(sampleReleaseJson, out ReleaseUpdateInfo? macX64, out _, UpdatePlatformTarget.MacOsX64) && macX64 != null,
            "Parse macOS x64 asset");
        AssertEqual("VelocityCSV-macOS-x64.app.zip", macX64!.AssetFileName, "Preferred macOS x64 asset");

        return Task.CompletedTask;
    }

    private static async Task TestLargeFileBenchmark(string dir)
    {
        const long RowCount = 1_500_000;
        string largePath = Path.Combine(dir, "benchmark_1_5m.csv");

        Console.WriteLine();
        var genSw = Stopwatch.StartNew();
        await LargeCsvGenerator.GenerateAsync(largePath, RowCount);
        genSw.Stop();
        long fileBytes = new FileInfo(largePath).Length;
        Console.WriteLine($"    Generated {RowCount:N0} rows ({fileBytes / (1024.0 * 1024.0):F1} MB) in {genSw.Elapsed.TotalSeconds:F2}s");

        // 1. Instant Open + Full SIMD Index
        var openSw = Stopwatch.StartNew();
        using var doc = CsvDocument.Open(largePath);
        TimeSpan instantOpen = openSw.Elapsed;
        AssertTrue(doc.DataRowCount > 50_000, "Initial synchronous preview rows ready");

        await doc.ContinueIndexingAsync();
        openSw.Stop();
        AssertEqual(RowCount, doc.DataRowCount, "Full 1,500,000 rows indexed");

        double indexMbPerSec = (fileBytes / (1024.0 * 1024.0)) / Math.Max(0.001, openSw.Elapsed.TotalSeconds);
        Console.WriteLine($"    Instant Open: {instantOpen.TotalMilliseconds:F1} ms | Full Index: {openSw.Elapsed.TotalMilliseconds:F0} ms ({indexMbPerSec:F0} MB/s)");

        // 2. Random Row Access near end of file
        var seekSw = Stopwatch.StartNew();
        string tailTxn = doc.GetCell(1_499_999, 0);
        seekSw.Stop();
        AssertEqual("TXN-001500000", tailTxn, "Last row random access");
        Console.WriteLine($"    Random Seek to Row #1,500,000: {seekSw.Elapsed.TotalMicroseconds:F1} µs");

        // 3. Multi-Core Regex FindAll across 1.5M rows x 8 cols (12,000,000 cells!)
        var regexOpts = new SearchOptions
        {
            SearchPattern = @"^TXN-00149999\d$",
            UseRegex = true,
            TargetColumn = 0
        };
        CsvSearchEngine.TryCompileQuery(regexOpts, out var regexQuery, out _);
        SearchSummary findSummary = await CsvSearchEngine.FindAllAsync(doc, regexQuery!);
        AssertEqual(10L, findSummary.TotalMatches, "Exact regex hits (0..9) in 1.5M rows");
        double rowsPerSec = RowCount / Math.Max(0.001, findSummary.Elapsed.TotalSeconds);
        Console.WriteLine($"    Multi-Core Regex Scan (1.5M rows): {findSummary.Elapsed.TotalMilliseconds:F0} ms ({rowsPerSec:N0} rows/sec)");

        // 4. Edit a few rows & test Block-Copy Streaming Save speed
        doc.SetCell(0, 6, "VERIFIED_FIRST");
        doc.SetCell(750_000, 6, "VERIFIED_MIDDLE");
        doc.SetCell(1_499_999, 6, "VERIFIED_LAST");

        var saveSw = Stopwatch.StartNew();
        await doc.SaveAsync(largePath);
        saveSw.Stop();

        AssertEqual("VERIFIED_FIRST", doc.GetCell(0, 6));
        AssertEqual("VERIFIED_MIDDLE", doc.GetCell(750_000, 6));
        AssertEqual("VERIFIED_LAST", doc.GetCell(1_499_999, 6));

        double saveMbPerSec = (fileBytes / (1024.0 * 1024.0)) / Math.Max(0.001, saveSw.Elapsed.TotalSeconds);
        long managedRamMb = GC.GetTotalMemory(forceFullCollection: true) / (1024 * 1024);
        Console.WriteLine($"    Block-Copy Streaming Save: {saveSw.Elapsed.TotalMilliseconds:F0} ms ({saveMbPerSec:F0} MB/s) | Managed Heap: {managedRamMb} MB");
        Console.Write("    Result: ");
    }
}
