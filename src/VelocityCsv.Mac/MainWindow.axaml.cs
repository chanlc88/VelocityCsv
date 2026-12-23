using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VelocityCsv.Core;
using VelocityCsv.Mac.Controls;
using VelocityCsv.Mac.Dialogs;

namespace VelocityCsv.Mac;

public partial class MainWindow : Window
{
    private CsvDocument? _document;
    private CsvDataView? _dataView;
    private CancellationTokenSource? _indexingCts;
    private CancellationTokenSource? _activeOpCts;
    private bool _suppressFormulaSync;
    private bool _suppressDelimiterComboEvent;
    private bool _allowCloseBypass;
    private readonly DispatcherTimer _telemetryTimer;
    private UpdateCheckResult? _latestBackgroundUpdateCheck;

    private sealed record SearchResultRowItem(SearchMatch Match, string DisplayLine)
    {
        public override string ToString() => DisplayLine;
    }

    public MainWindow() : this(null, false) { }

    public MainWindow(string? initialFilePath, bool justUpdated)
    {
        InitializeComponent();
        Icon = App.SharedWindowIcon;

        CsvGrid.ActiveCellChanged += CsvGrid_ActiveCellChanged;
        CsvGrid.DocumentMutated += (_, _) => OnDocumentMutated();
        CsvGrid.ColumnHeaderDoubleClicked += async (_, col) => await PromptRenameColumnAsync(col);
        CsvGrid.ColumnReorderRequested += (_, move) => PerformColumnMove(move.FromIndex, move.ToIndex);
        CsvGrid.ColumnSortRequested += async (_, req) => await ToggleHeaderSortAsync(req.Column, req.AppendMultiSort);
        CsvGrid.ColumnFilterSubmitted += async (_, req) => await ApplyColumnFilterAsync(req.Column, req.Expression);

        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);
        AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
        Closing += Window_Closing;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _telemetryTimer.Tick += (_, _) => UpdateMemoryIndicator();
        _telemetryTimer.Start();
        UpdateMemoryIndicator();

        Opened += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialFilePath) && File.Exists(initialFilePath))
            {
                await LoadFileAsync(initialFilePath);
            }
            else
            {
                AttachNewDocument(CsvDocument.CreateNew(columns: 8, initialDataRows: 30, hasHeader: true));
                if (justUpdated)
                {
                    SetStatus($"Updated successfully to VelocityCSV v{MacSelfUpdateCoordinator.CurrentVersionDisplay}!");
                }
            }
            CsvGrid.Focus();
            _ = CheckForUpdatesSilentlyOnStartupAsync();
        };
    }

    // ===================== DOCUMENT LIFECYCLE =====================

    private void AttachNewDocument(CsvDocument doc)
    {
        CancelBackgroundWork();
        _document?.Dispose();
        _document = doc;
        _dataView = new CsvDataView(doc);

        SyncHeaderAndDelimiterControls();
        RebuildSearchColumnScopeItems();
        CsvGrid.AttachDocument(doc, _dataView);
        UpdateTitleAndStatus();
        UpdateUndoRedoButtons();
    }

    private async Task LoadFileAsync(string filePath)
    {
        try
        {
            CancelBackgroundWork();
            SetStatus($"Opening {Path.GetFileName(filePath)}...", showProgress: true, indeterminate: true);

            var sw = Stopwatch.StartNew();
            CsvDocument doc = await Task.Run(() => CsvDocument.Open(filePath, initialIndexBytes: 12 * 1024 * 1024));
            sw.Stop();

            _document?.Dispose();
            _document = doc;
            _dataView = new CsvDataView(doc);

            SyncHeaderAndDelimiterControls();
            RebuildSearchColumnScopeItems();
            CsvGrid.AttachDocument(doc, _dataView);
            CloseResultsDrawer();
            UpdateTitleAndStatus();
            UpdateUndoRedoButtons();

            string encName = doc.CurrentSourceEncodingOption.DisplayName;
            if (doc.IsIndexingComplete)
            {
                SetStatus($"Opened {Path.GetFileName(filePath)} ({doc.DataRowCount:N0} rows, {encName}, {FormatBytes(doc.OriginalFileSizeBytes)}) in {sw.Elapsed.TotalMilliseconds:F0} ms.");
            }
            else
            {
                StartBackgroundIndexing(doc, sw.Elapsed);
            }
        }
        catch (Exception ex)
        {
            SetStatus("Failed to open file.");
            await MacMessageBox.ShowInfoAsync(this, "Open Error", $"Could not open file:\n{ex.Message}");
        }
    }

    private void StartBackgroundIndexing(CsvDocument doc, TimeSpan initialOpenTime)
    {
        _indexingCts?.Cancel();
        _indexingCts = new CancellationTokenSource();
        CancellationToken ct = _indexingCts.Token;

        var fullSw = Stopwatch.StartNew();
        var progress = new Progress<IndexingProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (doc != _document) return;
                double pct = p.TotalBytes > 0 ? (100.0 * p.BytesProcessed / p.TotalBytes) : 100.0;
                SetStatus(
                    $"Indexing {FormatBytes(p.BytesProcessed)} / {FormatBytes(p.TotalBytes)} ({pct:F1}%) — {doc.DataRowCount:N0} rows...",
                    showProgress: !p.IsComplete,
                    progressPercent: pct,
                    cancellable: false);
                UpdateTitleAndStatus();
                CsvGrid.NotifyBackgroundRowsExtended();
            });
        });

        _ = doc.ContinueIndexingAsync(
            onRowsUpdated: _ =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (doc == _document)
                    {
                        CsvGrid.NotifyBackgroundRowsExtended();
                        UpdateTitleAndStatus();
                    }
                }, DispatcherPriority.Background);
            },
            progress: progress,
            ct: ct).ContinueWith(t =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (doc != _document) return;
                fullSw.Stop();
                if (t.IsFaulted)
                {
                    SetStatus($"Indexing error: {t.Exception?.GetBaseException().Message}");
                }
                else if (!t.IsCanceled)
                {
                    CsvGrid.NotifyBackgroundRowsExtended();
                    UpdateTitleAndStatus();
                    SetStatus(
                        $"Ready — {doc.DataRowCount:N0} rows ({doc.CurrentSourceEncodingOption.DisplayName}, {FormatBytes(doc.OriginalFileSizeBytes)}) | Preview in {initialOpenTime.TotalMilliseconds:F0} ms, full index in {fullSw.Elapsed.TotalSeconds:F2}s.");
                }
            });
        }, TaskScheduler.Default);
    }

    private async Task<bool> SaveCurrentDocumentAsync(bool saveAs)
    {
        if (_document == null) return false;
        CsvGrid.CommitInlineEdit();

        string? targetPath = _document.FilePath;
        if (saveAs || string.IsNullOrWhiteSpace(targetPath))
        {
            IStorageFile? picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save CSV File",
                SuggestedFileName = string.IsNullOrWhiteSpace(targetPath) ? "untitled.csv" : Path.GetFileName(targetPath),
                DefaultExtension = _document.Dialect.Delimiter == '\t' ? "tsv" : "csv",
                FileTypeChoices =
                [
                    new FilePickerFileType("CSV Files") { Patterns = ["*.csv"] },
                    new FilePickerFileType("TSV Files") { Patterns = ["*.tsv"] },
                    FilePickerFileTypes.All
                ]
            });

            targetPath = picked?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetPath)) return false;
        }

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var sw = Stopwatch.StartNew();
            var progress = new Progress<SaveProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.TotalRows > 0 ? (100.0 * p.RowsWritten / p.TotalRows) : 100;
                    SetStatus($"Saving {p.RowsWritten:N0} / {p.TotalRows:N0} rows ({pct:F0}%)...", showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            SetStatus($"Saving to {Path.GetFileName(targetPath)}...", showProgress: true, indeterminate: true, cancellable: true);
            await _document.SaveAsync(targetPath, progress, _activeOpCts.Token);
            sw.Stop();

            if (_dataView != null && !_dataView.IsIdentityView)
            {
                await RebuildDataViewAsync();
            }

            CsvGrid.RefreshData(preserveScrollAndSelection: true);
            UpdateTitleAndStatus();
            UpdateUndoRedoButtons();
            SetStatus($"Saved {Path.GetFileName(targetPath)} ({_document.DataRowCount:N0} rows, {_document.CurrentSourceEncodingOption.DisplayName}) in {sw.Elapsed.TotalSeconds:F2}s.");
            return true;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Save cancelled. Original file untouched.");
            return false;
        }
        catch (Exception ex)
        {
            SetStatus("Save failed.");
            await MacMessageBox.ShowInfoAsync(this, "Save Error", $"Failed to save file:\n{ex.Message}");
            return false;
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private async void ExportCurrentView_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _dataView == null) return;
        CsvGrid.CommitInlineEdit();

        IStorageFile? picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Filtered / Sorted View As CSV",
            SuggestedFileName = "exported_view.csv",
            DefaultExtension = _document.Dialect.Delimiter == '\t' ? "tsv" : "csv",
            FileTypeChoices =
            [
                new FilePickerFileType("CSV Files") { Patterns = ["*.csv"] },
                new FilePickerFileType("TSV Files") { Patterns = ["*.tsv"] },
                FilePickerFileTypes.All
            ]
        });

        string? targetPath = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(targetPath)) return;

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var sw = Stopwatch.StartNew();
            var progress = new Progress<SaveProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.TotalRows > 0 ? 100.0 * p.RowsWritten / p.TotalRows : 100;
                    SetStatus($"Exporting {p.RowsWritten:N0} / {p.TotalRows:N0} visible rows ({pct:F0}%)...", showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            await _dataView.ExportVisibleRowsAsync(targetPath, progress, _activeOpCts.Token);
            sw.Stop();
            SetStatus($"Exported {_dataView.ViewRowCount:N0} visible row(s) to {Path.GetFileName(targetPath)} in {sw.Elapsed.TotalSeconds:F2}s.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Export cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus("Export failed.");
            await MacMessageBox.ShowInfoAsync(this, "Export Error", ex.Message);
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private async Task<bool> ConfirmDiscardOrSaveIfDirtyAsync()
    {
        if (_document == null || !_document.IsDirty) return true;

        string name = string.IsNullOrEmpty(_document.FilePath) ? "Untitled.csv" : Path.GetFileName(_document.FilePath);
        PromptChoice res = await MacMessageBox.AskYesNoCancelAsync(
            this,
            "Unsaved Changes",
            $"Save changes to '{name}' before continuing?");

        return res switch
        {
            PromptChoice.Cancel => false,
            PromptChoice.No => true,
            PromptChoice.Yes => await SaveCurrentDocumentAsync(saveAs: false),
            _ => false
        };
    }

    // ===================== COLUMN REORDER, FILTER & MULTI-COLUMN SORT =====================

    private void PerformColumnMove(int fromIndex, int toIndex)
    {
        if (_document == null || fromIndex == toIndex) return;
        CsvGrid.CommitInlineEdit();
        string header = _document.GetColumnHeader(fromIndex);

        _document.MoveColumn(fromIndex, toIndex);
        _dataView?.RemapAfterColumnMove(fromIndex, toIndex);

        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        CsvGrid.NavigateToViewCell(CsvGrid.ActiveViewRow, toIndex, centerVertically: false);
        OnDocumentMutated();
        SetStatus($"Moved column '{header}' to {CsvDialect.GetExcelColumnName(toIndex)}.");
    }

    private void MoveColumnLeft_Click(object? sender, RoutedEventArgs e)
    {
        int col = CsvGrid.ActiveDataCell.Column;
        if (col > 0) PerformColumnMove(col, col - 1);
    }

    private void MoveColumnRight_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        int col = CsvGrid.ActiveDataCell.Column;
        if (col + 1 < _document.ColumnCount) PerformColumnMove(col, col + 1);
    }

    private void ToggleFilterBarMenu_Click(object? sender, RoutedEventArgs e)
        => SetFilterBarVisible(!CsvGrid.ShowFilterRow);

    private void FilterPill_Click(object? sender, RoutedEventArgs e)
        => SetFilterBarVisible(BtnFilterToggle.IsChecked == true);

    private void SetFilterBarVisible(bool show)
    {
        CsvGrid.ShowFilterRow = show;
        MenuToggleFilterRow.Header = show ? "✓ Show Column Filter Bar   (⇧⌘L)" : "Show Column Filter Bar   (⇧⌘L)";
        BtnFilterToggle.IsChecked = show;
        if (show && _document != null && _document.ColumnCount > 0)
        {
            CsvGrid.BeginFilterEdit(CsvGrid.ActiveDataCell.Column);
        }
    }

    private void FilterActiveColumn_Click(object? sender, RoutedEventArgs e)
    {
        SetFilterBarVisible(true);
        CsvGrid.BeginFilterEdit(CsvGrid.ActiveDataCell.Column);
    }

    private async Task ApplyColumnFilterAsync(int column, string expression)
    {
        if (_dataView == null) return;
        _dataView.SetColumnFilter(column, expression);
        await RebuildDataViewAsync();
    }

    private async void ClearFilters_Click(object? sender, RoutedEventArgs e)
    {
        if (_dataView == null || !_dataView.HasActiveFilters) return;
        _dataView.ClearAllFilters();
        await RebuildDataViewAsync();
    }

    private async Task ToggleHeaderSortAsync(int column, bool appendMultiSort)
    {
        if (_dataView == null) return;
        _dataView.ToggleColumnHeaderSort(column, appendMultiSort);
        await RebuildDataViewAsync();
    }

    private async void SortActiveAsc_Click(object? sender, RoutedEventArgs e)
    {
        if (_dataView == null) return;
        _dataView.SetSortCriteria([new SortCriterion(CsvGrid.ActiveDataCell.Column, SortDirection.Ascending)]);
        await RebuildDataViewAsync();
    }

    private async void SortActiveDesc_Click(object? sender, RoutedEventArgs e)
    {
        if (_dataView == null) return;
        _dataView.SetSortCriteria([new SortCriterion(CsvGrid.ActiveDataCell.Column, SortDirection.Descending)]);
        await RebuildDataViewAsync();
    }

    private async void OpenMultiSort_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _dataView == null) return;
        var dlg = new MacMultiSortDialog(_document.GetColumnHeaders(), _dataView.SortCriteria);
        await dlg.ShowDialog(this);
        if (dlg.Accepted)
        {
            _dataView.SetSortCriteria(dlg.ResultingCriteria);
            await RebuildDataViewAsync();
        }
    }

    private async void ClearSorts_Click(object? sender, RoutedEventArgs e)
    {
        if (_dataView == null || !_dataView.HasActiveSorts) return;
        _dataView.ClearAllSorts();
        await RebuildDataViewAsync();
    }

    private async void ResetView_Click(object? sender, RoutedEventArgs e)
    {
        if (_dataView == null) return;
        _dataView.ResetAll();
        await RebuildDataViewAsync();
        SetStatus("Cleared all filters and sorts — showing original document order.");
    }

    private async Task RebuildDataViewAsync()
    {
        if (_document == null || _dataView == null) return;

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var sw = Stopwatch.StartNew();
            var progress = new Progress<ViewTransformProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.Total > 0 ? 100.0 * p.Processed / p.Total : 0;
                    SetStatus($"{p.Stage} ({p.Processed:N0} / {p.Total:N0})...", showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            await _dataView.RebuildAsync(progress, _activeOpCts.Token);
            sw.Stop();

            BtnClearView.IsVisible = !_dataView.IsIdentityView;
            CsvGrid.RefreshData(preserveScrollAndSelection: false);
            UpdateTitleAndStatus();

            if (_dataView.IsIdentityView)
            {
                SetStatus($"Showing all {_document.DataRowCount:N0} rows.");
            }
            else
            {
                string filterInfo = _dataView.HasActiveFilters
                    ? $"{_dataView.ViewRowCount:N0} of {_document.DataRowCount:N0} rows matched"
                    : $"All {_dataView.ViewRowCount:N0} rows";
                string sortInfo = _dataView.HasActiveSorts
                    ? $" · Sorted by {_dataView.SortCriteria.Count} column(s)"
                    : "";
                SetStatus($"{filterInfo}{sortInfo} ({sw.Elapsed.TotalMilliseconds:F0} ms).");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Filter/sort cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Filter/sort error: {ex.Message}");
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    // ===================== CHARACTER ENCODING DIALOG =====================

    private async void OpenEncodingDialog_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;

        bool canReopen = !string.IsNullOrEmpty(_document.FilePath) && _document.OriginalFileSizeBytes > 0;
        var dlg = new MacEncodingDialog(
            _document.CurrentSourceEncodingOption,
            _document.TargetSaveEncodingOption,
            canReopen);

        await dlg.ShowDialog(this);
        if (dlg.ChosenAction == MacEncodingAction.None || dlg.SelectedEncoding == null) return;

        CsvEncodingOption chosen = dlg.SelectedEncoding;
        if (dlg.ChosenAction == MacEncodingAction.ReopenWithEncoding)
        {
            if (!await ConfirmDiscardOrSaveIfDirtyAsync()) return;
            CancelBackgroundWork();
            _document.ReopenWithEncoding(chosen);
            _dataView?.ResetAll();
            BtnClearView.IsVisible = false;
            RebuildSearchColumnScopeItems();
            CsvGrid.AttachDocument(_document, _dataView);
            UpdateTitleAndStatus();
            UpdateUndoRedoButtons();

            if (!_document.IsIndexingComplete)
                StartBackgroundIndexing(_document, TimeSpan.Zero);
            else
                SetStatus($"Reopened file using encoding: {chosen.DisplayName}.");
        }
        else if (dlg.ChosenAction == MacEncodingAction.ConvertOnSave)
        {
            _document.SetSaveEncoding(chosen);
            OnDocumentMutated();
            SetStatus($"File will be saved using {chosen.DisplayName} (press ⌘S to save, or ⌘Z to undo).");
        }
    }

    // ===================== UNDO / REDO STACK =====================

    private async void Undo_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || !_document.CanUndo) return;
        CsvGrid.CancelInlineEdit();
        string? desc = _document.UndoDescription;
        _document.Undo();
        await RefreshAfterHistoryJumpAsync($"Undid: {desc}");
    }

    private async void Redo_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || !_document.CanRedo) return;
        CsvGrid.CancelInlineEdit();
        string? desc = _document.RedoDescription;
        _document.Redo();
        await RefreshAfterHistoryJumpAsync($"Redid: {desc}");
    }

    private async void UndoHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        CsvGrid.CommitInlineEdit();

        var dlg = new MacUndoHistoryDialog(_document.GetUndoHistory(), _document.GetRedoHistory());
        await dlg.ShowDialog(this);
        if (dlg.Accepted && dlg.SelectedSteps > 0)
        {
            if (dlg.SelectedIsUndo)
            {
                int n = _document.UndoSteps(dlg.SelectedSteps);
                await RefreshAfterHistoryJumpAsync($"Undid {n} step(s) from history stack.");
            }
            else
            {
                int n = _document.RedoSteps(dlg.SelectedSteps);
                await RefreshAfterHistoryJumpAsync($"Redid {n} step(s) from history stack.");
            }
        }
    }

    private async Task RefreshAfterHistoryJumpAsync(string statusMsg)
    {
        if (_dataView != null && !_dataView.IsIdentityView)
        {
            await RebuildDataViewAsync();
        }
        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        OnDocumentMutated();
        SetStatus(statusMsg);
    }

    // ===================== MENU & TOOLBAR HANDLERS =====================

    private async void NewFile_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardOrSaveIfDirtyAsync()) return;
        AttachNewDocument(CsvDocument.CreateNew(columns: 8, initialDataRows: 30, hasHeader: true));
        BtnClearView.IsVisible = false;
        SetStatus("Created new CSV document.");
    }

    private async void OpenFile_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardOrSaveIfDirtyAsync()) return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open CSV / Delimited File",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("CSV & Delimited Files") { Patterns = ["*.csv", "*.tsv", "*.txt", "*.psv"] },
                FilePickerFileTypes.All
            ]
        });

        string? localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            BtnClearView.IsVisible = false;
            await LoadFileAsync(localPath);
        }
    }

    private async void SaveFile_Click(object? sender, RoutedEventArgs e) => await SaveCurrentDocumentAsync(saveAs: false);
    private async void SaveFileAs_Click(object? sender, RoutedEventArgs e) => await SaveCurrentDocumentAsync(saveAs: true);
    private void Exit_Click(object? sender, RoutedEventArgs e) => Close();

    private async void Copy_Click(object? sender, RoutedEventArgs e) => await CsvGrid.CopySelectionToClipboardAsync();
    private async void Paste_Click(object? sender, RoutedEventArgs e) => await CsvGrid.PasteFromClipboardAsync();
    private void ClearCells_Click(object? sender, RoutedEventArgs e) => CsvGrid.ClearSelectedCells();
    private void EditActiveCell_Click(object? sender, RoutedEventArgs e) => CsvGrid.BeginInlineEdit();

    private async void InsertRowAbove_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        CsvGrid.CommitInlineEdit();
        long row = CsvGrid.ActiveDataCell.DataRow;
        _document.InsertDataRow(row);
        if (_dataView != null && !_dataView.IsIdentityView) await RebuildDataViewAsync();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        OnDocumentMutated();
        SetStatus($"Inserted row at #{row + 1:N0}.");
    }

    private async void InsertRowBelow_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        CsvGrid.CommitInlineEdit();
        long row = Math.Min(_document.DataRowCount, CsvGrid.ActiveDataCell.DataRow + 1);
        _document.InsertDataRow(row);
        if (_dataView != null && !_dataView.IsIdentityView) await RebuildDataViewAsync();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        CsvGrid.NavigateToDataRow(row, CsvGrid.ActiveDataCell.Column, centerVertically: false);
        OnDocumentMutated();
        SetStatus($"Inserted row at #{row + 1:N0}.");
    }

    private async void DeleteSelectedRows_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _document.DataRowCount == 0 || _dataView == null) return;
        CsvGrid.CommitInlineEdit();
        var (minVR, maxVR, _, _) = CsvGrid.SelectionViewRange;

        if (_dataView.IsIdentityView)
        {
            long count = maxVR - minVR + 1;
            _document.DeleteDataRows(minVR, count);
            CsvGrid.RefreshData(preserveScrollAndSelection: true);
            OnDocumentMutated();
            SetStatus($"Deleted {count:N0} row(s).");
        }
        else
        {
            var targets = new List<long>((int)Math.Min(100_000, maxVR - minVR + 1));
            for (long vr = minVR; vr <= maxVR; vr++) targets.Add(_dataView.ViewRowToDataRow(vr));
            targets.Sort();
            for (int i = targets.Count - 1; i >= 0; i--) _document.DeleteDataRows(targets[i], 1);
            await RebuildDataViewAsync();
            OnDocumentMutated();
            SetStatus($"Deleted {targets.Count:N0} filtered row(s).");
        }
    }

    private void InsertColumnLeft_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        CsvGrid.CommitInlineEdit();
        int col = CsvGrid.ActiveDataCell.Column;
        _document.InsertColumn(col);
        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        OnDocumentMutated();
        SetStatus($"Inserted column at {CsvDialect.GetExcelColumnName(col)}.");
    }

    private void InsertColumnRight_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        CsvGrid.CommitInlineEdit();
        int col = Math.Min(_document.ColumnCount, CsvGrid.ActiveDataCell.Column + 1);
        _document.InsertColumn(col);
        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        CsvGrid.NavigateToViewCell(CsvGrid.ActiveViewRow, col, centerVertically: false);
        OnDocumentMutated();
        SetStatus($"Inserted column at {CsvDialect.GetExcelColumnName(col)}.");
    }

    private async void RenameColumn_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        await PromptRenameColumnAsync(CsvGrid.ActiveDataCell.Column);
    }

    private async Task PromptRenameColumnAsync(int colIndex)
    {
        if (_document == null || colIndex < 0 || colIndex >= _document.ColumnCount) return;
        string current = _document.GetColumnHeader(colIndex);
        string? updated = await MacMessageBox.PromptInputAsync(
            this,
            "Rename Column",
            $"Enter new header name for column {CsvDialect.GetExcelColumnName(colIndex)}:",
            current);

        if (updated != null && !string.Equals(current, updated, StringComparison.Ordinal))
        {
            _document.RenameColumnHeader(colIndex, updated);
            RebuildSearchColumnScopeItems();
            CsvGrid.RefreshData(preserveScrollAndSelection: true);
            OnDocumentMutated();
        }
    }

    private void DeleteColumn_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _document.ColumnCount <= 1) return;
        CsvGrid.CommitInlineEdit();
        int col = CsvGrid.ActiveDataCell.Column;
        string name = _document.GetColumnHeader(col);
        _document.DeleteColumn(col);
        _dataView?.SetColumnFilter(col, null);
        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        OnDocumentMutated();
        SetStatus($"Deleted column '{name}'.");
    }

    private async void GoToRow_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _document.DataRowCount == 0) return;
        string? input = await MacMessageBox.PromptInputAsync(
            this,
            "Go To Row",
            $"Enter row number (1 to {_document.DataRowCount:N0}):",
            (CsvGrid.ActiveDataCell.DataRow + 1).ToString(CultureInfo.InvariantCulture));

        if (string.IsNullOrWhiteSpace(input)) return;
        string cleaned = input.Replace(",", "").Replace("_", "").Trim();
        if (long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out long row1Based))
        {
            long target = Math.Clamp(row1Based - 1, 0, _document.DataRowCount - 1);
            if (!CsvGrid.NavigateToDataRow(target, CsvGrid.ActiveDataCell.Column, centerVertically: true))
            {
                SetStatus($"Row #{target + 1:N0} is currently hidden by an active column filter.");
            }
            else
            {
                CsvGrid.Focus();
                SetStatus($"Jumped to row #{target + 1:N0}.");
            }
        }
    }

    private async void GenerateTestCsv_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardOrSaveIfDirtyAsync()) return;

        string? countStr = await MacMessageBox.PromptInputAsync(
            this,
            "Generate Large Test CSV",
            "How many rows should be generated? (e.g. 2,000,000 ≈ 230 MB; 10,000,000 ≈ 1.15 GB)",
            "2,000,000");

        if (string.IsNullOrWhiteSpace(countStr)) return;
        if (!long.TryParse(countStr.Replace(",", "").Replace("_", "").Trim(), out long rows) || rows <= 0)
        {
            await MacMessageBox.ShowInfoAsync(this, "Invalid Number", "Please enter a valid positive row count.");
            return;
        }

        IStorageFile? picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Generated Test CSV",
            SuggestedFileName = $"sample_{rows}_rows.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV Files") { Patterns = ["*.csv"] }]
        });

        string? target = picked?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(target)) return;

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var sw = Stopwatch.StartNew();
            var progress = new Progress<(long Written, long Total)>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = 100.0 * p.Written / p.Total;
                    SetStatus($"Generating {p.Written:N0} / {p.Total:N0} rows ({pct:F0}%)...", showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            await LargeCsvGenerator.GenerateAsync(target, rows, progress, _activeOpCts.Token);
            sw.Stop();

            SetStatus($"Generated {rows:N0} rows in {sw.Elapsed.TotalSeconds:F2}s. Opening...");
            await LoadFileAsync(target);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Test CSV generation cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus("Generation failed.");
            await MacMessageBox.ShowInfoAsync(this, "Generator Error", ex.Message);
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    // ===================== HEADER & DELIMITER =====================

    private void ToggleHeaderRowMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        SetHeaderRowMode(!_document.HasHeaderRow);
    }

    private void HeaderPill_Click(object? sender, RoutedEventArgs e) => SetHeaderRowMode(BtnHeaderToggle.IsChecked == true);

    private async void SetHeaderRowMode(bool hasHeader)
    {
        if (_document == null) return;
        _document.HasHeaderRow = hasHeader;
        MenuHasHeader.Header = hasHeader ? "✓ First Row is Header" : "First Row is Header";
        BtnHeaderToggle.IsChecked = hasHeader;
        if (_dataView != null && !_dataView.IsIdentityView) await RebuildDataViewAsync();
        RebuildSearchColumnScopeItems();
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        UpdateTitleAndStatus();
    }

    private async void ChangeDelimiterMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string tag && tag.Length > 0) await ApplyNewDelimiterAsync(tag[0]);
    }

    private async void DelimiterCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressDelimiterComboEvent || _document == null) return;
        if (DelimiterCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag.Length > 0)
        {
            await ApplyNewDelimiterAsync(tag[0]);
        }
    }

    private async Task ApplyNewDelimiterAsync(char delim)
    {
        if (_document == null || _document.Dialect.Delimiter == delim) return;
        if (!await ConfirmDiscardOrSaveIfDirtyAsync())
        {
            SyncHeaderAndDelimiterControls();
            return;
        }

        CancelBackgroundWork();
        _document.ChangeDelimiter(delim);
        _dataView?.ResetAll();
        BtnClearView.IsVisible = false;
        SyncHeaderAndDelimiterControls();
        RebuildSearchColumnScopeItems();
        CsvGrid.AttachDocument(_document, _dataView);
        UpdateTitleAndStatus();
        UpdateUndoRedoButtons();

        if (!_document.IsIndexingComplete)
        {
            StartBackgroundIndexing(_document, TimeSpan.Zero);
        }
    }

    private void SyncHeaderAndDelimiterControls()
    {
        if (_document == null) return;
        MenuHasHeader.Header = _document.HasHeaderRow ? "✓ First Row is Header" : "First Row is Header";
        BtnHeaderToggle.IsChecked = _document.HasHeaderRow;

        _suppressDelimiterComboEvent = true;
        DelimiterCombo.SelectedIndex = _document.Dialect.Delimiter switch
        {
            '\t' => 1,
            ';' => 2,
            '|' => 3,
            _ => 0
        };
        _suppressDelimiterComboEvent = false;
    }

    // ===================== FORMULA BAR =====================

    private void CsvGrid_ActiveCellChanged(object? sender, ActiveCellChangedEventArgs e)
    {
        string colLetter = CsvDialect.GetExcelColumnName(e.Column);
        string colTitle = string.IsNullOrWhiteSpace(e.ColumnHeader) || e.ColumnHeader == colLetter
            ? colLetter
            : $"{colLetter} ({e.ColumnHeader})";

        CellAddressBadge.Text = $"R{e.DataRow + 1:N0} · {colTitle}";

        _suppressFormulaSync = true;
        FormulaTextBox.Text = e.CellText;
        _suppressFormulaSync = false;

        UpdateLiveSearchPreview();
    }

    private void FormulaTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            CommitFormulaBarValue();
            CsvGrid.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_document != null)
            {
                var cell = CsvGrid.ActiveDataCell;
                FormulaTextBox.Text = _document.GetCell(cell.DataRow, cell.Column);
            }
            CsvGrid.Focus();
            e.Handled = true;
        }
    }

    private void ApplyFormulaBar_Click(object? sender, RoutedEventArgs e)
    {
        CommitFormulaBarValue();
        CsvGrid.Focus();
    }

    private void CommitFormulaBarValue()
    {
        if (_suppressFormulaSync || _document == null || _document.DataRowCount == 0) return;
        var cell = CsvGrid.ActiveDataCell;
        _document.SetCell(cell.DataRow, cell.Column, FormulaTextBox.Text ?? string.Empty);
        CsvGrid.RefreshData(preserveScrollAndSelection: true);
        OnDocumentMutated();
    }

    // ===================== SEARCH & REGEX REPLACE =====================

    private void ShowFind_Click(object? sender, RoutedEventArgs e) => OpenFindReplaceBar(showReplace: false);
    private void ShowReplace_Click(object? sender, RoutedEventArgs e) => OpenFindReplaceBar(showReplace: true);

    private void OpenFindReplaceBar(bool showReplace)
    {
        FindReplacePanel.IsVisible = true;
        ReplaceRowGrid.IsVisible = showReplace;
        FindInputBox.Focus();
        FindInputBox.SelectAll();
        UpdateLiveSearchPreview();
    }

    private void CloseFindBar_Click(object? sender, RoutedEventArgs e)
    {
        FindReplacePanel.IsVisible = false;
        CsvGrid.Focus();
    }

    private void RebuildSearchColumnScopeItems()
    {
        int prevIndex = SearchColumnScopeCombo.SelectedIndex;
        SearchColumnScopeCombo.Items.Clear();
        SearchColumnScopeCombo.Items.Add(new ComboBoxItem { Content = "All Columns", Tag = -1 });

        if (_document != null)
        {
            string[] headers = _document.GetColumnHeaders();
            for (int c = 0; c < headers.Length; c++)
            {
                string letter = CsvDialect.GetExcelColumnName(c);
                string label = headers[c] == letter ? $"Col {letter}" : $"{letter}: {headers[c]}";
                SearchColumnScopeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = c });
            }
        }

        SearchColumnScopeCombo.SelectedIndex = (prevIndex >= 0 && prevIndex < SearchColumnScopeCombo.Items.Count)
            ? prevIndex
            : 0;
    }

    private SearchOptions BuildSearchOptions()
    {
        int? targetCol = null;
        if (SearchColumnScopeCombo.SelectedItem is ComboBoxItem item && item.Tag is int colIdx && colIdx >= 0)
        {
            targetCol = colIdx;
        }

        return new SearchOptions
        {
            SearchPattern = FindInputBox.Text ?? string.Empty,
            ReplacementText = ReplaceInputBox.Text ?? string.Empty,
            UseRegex = ToggleRegex.IsChecked == true,
            MatchCase = ToggleMatchCase.IsChecked == true,
            WholeCell = ToggleWholeCell.IsChecked == true,
            TargetColumn = targetCol,
            WrapAround = true
        };
    }

    private void SearchInputs_Changed(object? sender, TextChangedEventArgs e) => UpdateLiveSearchPreview();
    private void SearchOptionToggle_Click(object? sender, RoutedEventArgs e) => UpdateLiveSearchPreview();
    private void SearchColumnScope_Changed(object? sender, SelectionChangedEventArgs e) => UpdateLiveSearchPreview();

    private void UpdateLiveSearchPreview()
    {
        if (!FindReplacePanel.IsVisible) return;

        SearchOptions opts = BuildSearchOptions();
        if (string.IsNullOrEmpty(opts.SearchPattern))
        {
            SearchFeedbackText.IsVisible = false;
            BtnReplaceOne.IsEnabled = true;
            BtnReplaceAll.IsEnabled = true;
            return;
        }

        string sampleCell = _document != null && _document.DataRowCount > 0
            ? _document.GetCell(CsvGrid.ActiveDataCell.DataRow, CsvGrid.ActiveDataCell.Column)
            : string.Empty;

        var (isValid, matchesSample, previewOut, error) = CsvSearchEngine.PreviewReplacement(sampleCell, opts);
        if (!isValid)
        {
            SearchFeedbackText.Text = $"Regex Error: {error}";
            SearchFeedbackText.Foreground = Brush.Parse("#F87171");
            SearchFeedbackText.IsVisible = true;
            BtnReplaceOne.IsEnabled = false;
            BtnReplaceAll.IsEnabled = false;
            return;
        }

        BtnReplaceOne.IsEnabled = true;
        BtnReplaceAll.IsEnabled = true;

        if (matchesSample && ReplaceRowGrid.IsVisible)
        {
            SearchFeedbackText.Text = $"Active cell match preview:  \"{Truncate(sampleCell, 55)}\"  →  \"{Truncate(previewOut, 55)}\"";
            SearchFeedbackText.Foreground = Brush.Parse("#34D399");
            SearchFeedbackText.IsVisible = true;
        }
        else if (matchesSample)
        {
            SearchFeedbackText.Text = "Active cell matches current pattern.";
            SearchFeedbackText.Foreground = Brush.Parse("#38BDF8");
            SearchFeedbackText.IsVisible = true;
        }
        else
        {
            SearchFeedbackText.IsVisible = false;
        }
    }

    private void FindInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            bool backward = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            _ = RunFindStepAsync(forward: !backward);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FindReplacePanel.IsVisible = false;
            CsvGrid.Focus();
            e.Handled = true;
        }
    }

    private void ReplaceInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = RunReplaceAndAdvanceAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FindReplacePanel.IsVisible = false;
            CsvGrid.Focus();
            e.Handled = true;
        }
    }

    private async void FindNext_Click(object? sender, RoutedEventArgs e) => await RunFindStepAsync(forward: true);
    private async void FindPrev_Click(object? sender, RoutedEventArgs e) => await RunFindStepAsync(forward: false);
    private async void ReplaceNext_Click(object? sender, RoutedEventArgs e) => await RunReplaceAndAdvanceAsync();

    private async Task RunFindStepAsync(bool forward)
    {
        if (_document == null || _document.DataRowCount == 0) return;

        if (!FindReplacePanel.IsVisible)
        {
            OpenFindReplaceBar(showReplace: false);
            return;
        }

        SearchOptions opts = BuildSearchOptions();
        if (!CsvSearchEngine.TryCompileQuery(opts, out var query, out string? err) || query == null)
        {
            SetStatus(err ?? "Invalid search pattern.");
            return;
        }

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<SearchProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.TotalRows > 0 ? Math.Min(100, 100.0 * p.RowsScanned / p.TotalRows) : 0;
                    SetStatus($"Searching... ({p.RowsScanned:N0} rows scanned)", showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            SearchMatch? hit = await CsvSearchEngine.FindNextAsync(
                _document,
                query,
                CsvGrid.ActiveDataCell,
                searchForward: forward,
                includeStartCell: false,
                progress: progress,
                ct: _activeOpCts.Token);

            if (hit is SearchMatch m)
            {
                if (!CsvGrid.NavigateToDataRow(m.DataRow, m.Column, centerVertically: true))
                {
                    SetStatus($"Match at Row #{m.DataRow + 1:N0} (hidden by active filter — click Reset View to display).");
                }
                else
                {
                    SetStatus($"Match at Row #{m.DataRow + 1:N0}, Col {CsvDialect.GetExcelColumnName(m.Column)}.");
                }
            }
            else
            {
                SetStatus($"No matches found for \"{opts.SearchPattern}\".");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Search cancelled.");
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private async Task RunReplaceAndAdvanceAsync()
    {
        if (_document == null || _document.DataRowCount == 0) return;

        SearchOptions opts = BuildSearchOptions();
        if (!CsvSearchEngine.TryCompileQuery(opts, out var query, out string? err) || query == null)
        {
            SetStatus(err ?? "Invalid search/replace pattern.");
            return;
        }

        CsvGrid.CommitInlineEdit();

        bool replacedCurrent = CsvSearchEngine.ReplaceSingleCell(_document, CsvGrid.ActiveDataCell, query);
        if (replacedCurrent)
        {
            CsvGrid.RefreshData(preserveScrollAndSelection: true);
            OnDocumentMutated();
        }

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();
        try
        {
            SearchMatch? next = await CsvSearchEngine.FindNextAsync(
                _document,
                query,
                CsvGrid.ActiveDataCell,
                searchForward: true,
                includeStartCell: false,
                ct: _activeOpCts.Token);

            if (next is SearchMatch m)
            {
                CsvGrid.NavigateToDataRow(m.DataRow, m.Column, centerVertically: true);
                SetStatus(replacedCurrent
                    ? $"Replaced cell and moved to next match at Row #{m.DataRow + 1:N0}."
                    : $"Moved to match at Row #{m.DataRow + 1:N0}. Click Replace again to replace.");
            }
            else
            {
                SetStatus(replacedCurrent ? "Replaced final match in file." : "No matching cells found.");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Search cancelled.");
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private async void FindAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _document.DataRowCount == 0) return;

        if (!FindReplacePanel.IsVisible)
        {
            OpenFindReplaceBar(showReplace: false);
            return;
        }

        SearchOptions opts = BuildSearchOptions();
        if (!CsvSearchEngine.TryCompileQuery(opts, out var query, out string? err) || query == null)
        {
            SetStatus(err ?? "Enter a valid search pattern.");
            return;
        }

        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<SearchProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.TotalRows > 0 ? 100.0 * p.RowsScanned / p.TotalRows : 0;
                    SetStatus($"Scanning all cores: {p.RowsScanned:N0} / {p.TotalRows:N0} rows ({p.MatchesFound:N0} matches)...",
                        showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            SearchSummary summary = await CsvSearchEngine.FindAllAsync(_document, query, maxSampleResults: 1000, progress, _activeOpCts.Token);

            string[] headers = _document.GetColumnHeaders();
            var listItems = new List<SearchResultRowItem>(summary.SampleMatches.Count);
            foreach (SearchMatch m in summary.SampleMatches)
            {
                string colLabel = m.Column < headers.Length ? headers[m.Column] : CsvDialect.GetExcelColumnName(m.Column);
                string line = $"Row {m.DataRow + 1,11:N0}  |  Col {CsvDialect.GetExcelColumnName(m.Column),-3} ({colLabel})  |  {m.CellPreview}";
                listItems.Add(new SearchResultRowItem(m, line));
            }

            SearchResultsList.ItemsSource = listItems;
            string capNote = summary.TotalMatches > summary.SampleMatches.Count
                ? $" (showing first {summary.SampleMatches.Count:N0})"
                : string.Empty;

            ResultsDrawerHeader.Text = $"Found {summary.TotalMatches:N0} match(es) in {summary.Elapsed.TotalSeconds:F2}s{capNote} — Click any result to jump";
            OpenResultsDrawer();
            SetStatus($"Find All complete: {summary.TotalMatches:N0} matches in {summary.Elapsed.TotalSeconds:F2}s.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Find All cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Search error: {ex.Message}");
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private async void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_document == null || _document.DataRowCount == 0) return;

        SearchOptions opts = BuildSearchOptions();
        if (!CsvSearchEngine.TryCompileQuery(opts, out var query, out string? err) || query == null)
        {
            await MacMessageBox.ShowInfoAsync(this, "Replace All", err ?? "Invalid search pattern.");
            return;
        }

        CsvGrid.CommitInlineEdit();
        CancelActiveOperationOnly();
        _activeOpCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<SearchProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    double pct = p.TotalRows > 0 ? 100.0 * p.RowsScanned / p.TotalRows : 0;
                    SetStatus($"Replacing across file: {p.RowsScanned:N0} / {p.TotalRows:N0} rows ({p.MatchesFound:N0} replacements)...",
                        showProgress: true, progressPercent: pct, cancellable: true);
                });
            });

            SetStatus("Running Replace All...", showProgress: true, indeterminate: true, cancellable: true);
            ReplaceSummary res = await CsvSearchEngine.ReplaceAllAsync(_document, query, progress, _activeOpCts.Token);

            if (_dataView != null && !_dataView.IsIdentityView)
            {
                await RebuildDataViewAsync();
            }

            CsvGrid.RefreshData(preserveScrollAndSelection: true);
            OnDocumentMutated();

            string swapNote = res.UsedStreamingSwap
                ? " (streamed via disk swap for low RAM — press ⌘S to save)"
                : " (⌘Z to Undo)";

            SetStatus($"Replaced {res.OccurrencesReplaced:N0} occurrence(s) across {res.CellsModified:N0} cell(s) in {res.Elapsed.TotalSeconds:F2}s{swapNote}.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Replace All cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus("Replace All failed.");
            await MacMessageBox.ShowInfoAsync(this, "Replace Error", ex.Message);
        }
        finally
        {
            _activeOpCts?.Dispose();
            _activeOpCts = null;
        }
    }

    private void OpenResultsDrawer()
    {
        ResultsSplitter.IsVisible = true;
        ResultsDrawer.IsVisible = true;
        CenterSplitGrid.RowDefinitions[1].Height = new GridLength(5);
        if (CenterSplitGrid.RowDefinitions[2].Height.Value < 80)
        {
            CenterSplitGrid.RowDefinitions[2].Height = new GridLength(190);
        }
    }

    private void CloseResultsDrawer()
    {
        ResultsSplitter.IsVisible = false;
        ResultsDrawer.IsVisible = false;
        CenterSplitGrid.RowDefinitions[1].Height = new GridLength(0);
        CenterSplitGrid.RowDefinitions[2].Height = new GridLength(0);
    }

    private void CloseResultsDrawer_Click(object? sender, RoutedEventArgs e) => CloseResultsDrawer();

    private void SearchResultsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SearchResultsList.SelectedItem is SearchResultRowItem item)
        {
            if (!CsvGrid.NavigateToDataRow(item.Match.DataRow, item.Match.Column, centerVertically: true))
            {
                SetStatus($"Row #{item.Match.DataRow + 1:N0} is hidden by an active filter — click Reset View to display.");
            }
        }
    }

    // ===================== HELP & AUTO-UPDATER =====================

    private async Task CheckForUpdatesSilentlyOnStartupAsync()
    {
        try
        {
            await Task.Delay(2500);
            UpdateCheckResult res = await AppUpdateChecker.CheckForUpdatesAsync(MacSelfUpdateCoordinator.CurrentVersion);
            if (res.IsUpdateAvailable && res.LatestRelease != null)
            {
                _latestBackgroundUpdateCheck = res;
                BtnUpdateAvailable.Content = $"⬇ Update to {res.LatestRelease.TagName}";
                BtnUpdateAvailable.IsVisible = true;
            }
        }
        catch { }
    }

    private async void CheckForUpdates_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new MacUpdateDialog(ConfirmDiscardOrSaveIfDirtyAsync, _latestBackgroundUpdateCheck);
        await dlg.ShowDialog(this);
        _latestBackgroundUpdateCheck = null;
    }

    private void OpenGitHubRepo_Click(object? sender, RoutedEventArgs e)
        => MacAboutDialog.OpenUrl($"https://github.com/{AppUpdateChecker.RepoOwner}/{AppUpdateChecker.RepoName}");

    private async void About_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new MacAboutDialog();
        await dlg.ShowDialog(this);
    }

    // ===================== GLOBAL SHORTCUTS, DRAG-DROP & CLOSING =====================

    private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        bool primary = OperatingSystem.IsMacOS()
            ? e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control)
            : e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (primary && e.Key == Key.N)
        {
            NewFile_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && e.Key == Key.O)
        {
            OpenFile_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && shift && e.Key == Key.S)
        {
            SaveFileAs_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && e.Key == Key.S)
        {
            SaveFile_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && shift && e.Key == Key.L)
        {
            SetFilterBarVisible(!CsvGrid.ShowFilterRow);
            e.Handled = true;
        }
        else if (primary && shift && e.Key == Key.H)
        {
            UndoHistory_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && alt && e.Key == Key.F)
        {
            OpenFindReplaceBar(showReplace: true);
            e.Handled = true;
        }
        else if (primary && shift && e.Key == Key.F)
        {
            OpenFindReplaceBar(showReplace: false);
            FindAll_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && e.Key == Key.F)
        {
            OpenFindReplaceBar(showReplace: false);
            e.Handled = true;
        }
        else if (primary && e.Key == Key.H && !OperatingSystem.IsMacOS())
        {
            OpenFindReplaceBar(showReplace: true);
            e.Handled = true;
        }
        else if (primary && e.Key == Key.G)
        {
            GoToRow_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F3)
        {
            _ = RunFindStepAsync(forward: !shift);
            e.Handled = true;
        }
        else if (primary && shift && e.Key == Key.Z && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            Redo_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && e.Key == Key.Z && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            Undo_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (primary && e.Key == Key.Y && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            Redo_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        IEnumerable<IStorageItem>? items = e.Data.GetFiles();
        string? firstPath = items?.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(firstPath) && File.Exists(firstPath))
        {
            if (!await ConfirmDiscardOrSaveIfDirtyAsync()) return;
            BtnClearView.IsVisible = false;
            await LoadFileAsync(firstPath);
        }
    }

    private async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseBypass || _document == null || !_document.IsDirty)
        {
            _telemetryTimer.Stop();
            CancelBackgroundWork();
            _document?.Dispose();
            return;
        }

        e.Cancel = true;
        if (await ConfirmDiscardOrSaveIfDirtyAsync())
        {
            _allowCloseBypass = true;
            Close();
        }
    }

    private void CancelOperation_Click(object? sender, RoutedEventArgs e) => CancelActiveOperationOnly();

    private void CancelActiveOperationOnly()
    {
        try { _activeOpCts?.Cancel(); } catch { }
    }

    private void CancelBackgroundWork()
    {
        try { _activeOpCts?.Cancel(); } catch { }
        try { _indexingCts?.Cancel(); } catch { }
    }

    private void OnDocumentMutated()
    {
        UpdateTitleAndStatus();
        UpdateUndoRedoButtons();
        UpdateLiveSearchPreview();
    }

    private void UpdateUndoRedoButtons()
    {
        bool canUndo = _document?.CanUndo ?? false;
        bool canRedo = _document?.CanRedo ?? false;
        int undoCount = _document?.UndoCount ?? 0;
        int redoCount = _document?.RedoCount ?? 0;

        BtnUndo.IsEnabled = canUndo;
        BtnRedo.IsEnabled = canRedo;
        BtnUndoHistory.IsEnabled = canUndo || canRedo;
        BtnUndoHistory.Content = (undoCount + redoCount) > 0 ? $"▾ Stack ({undoCount})" : "▾ Stack";

        MenuUndo.IsEnabled = canUndo;
        MenuRedo.IsEnabled = canRedo;

        MenuUndo.Header = canUndo ? $"Undo ({_document!.UndoDescription})   (⌘Z)" : "Undo   (⌘Z)";
        MenuRedo.Header = canRedo ? $"Redo ({_document!.RedoDescription})   (⇧⌘Z)" : "Redo   (⇧⌘Z)";
    }

    private void UpdateTitleAndStatus()
    {
        if (_document == null)
        {
            Title = "VelocityCSV";
            return;
        }

        string fileName = string.IsNullOrEmpty(_document.FilePath) ? "Untitled.csv" : Path.GetFileName(_document.FilePath);
        string dirtyMark = _document.IsDirty ? " ●" : string.Empty;
        Title = $"{fileName}{dirtyMark} — VelocityCSV";

        string indexingSuffix = _document.IsIndexingComplete ? "" : "+";
        if (_dataView != null && _dataView.HasActiveFilters)
        {
            StatusRowsText.Text = $"Rows: {_dataView.ViewRowCount:N0} / {_document.DataRowCount:N0}";
        }
        else
        {
            StatusRowsText.Text = $"Rows: {_document.DataRowCount:N0}{indexingSuffix}";
        }

        StatusColsText.Text = $"Cols: {_document.ColumnCount:N0}";

        CsvEncodingOption srcEnc = _document.CurrentSourceEncodingOption;
        CsvEncodingOption dstEnc = _document.TargetSaveEncodingOption;
        BtnStatusEncoding.Content = srcEnc.Id == dstEnc.Id
            ? srcEnc.DisplayName
            : $"{srcEnc.DisplayName} → {dstEnc.DisplayName}";

        StatusFileSizeText.Text = string.IsNullOrEmpty(_document.FilePath)
            ? "Unsaved Buffer"
            : FormatBytes(_document.OriginalFileSizeBytes);
    }

    private void UpdateMemoryIndicator()
    {
        using var proc = Process.GetCurrentProcess();
        double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
        StatusMemoryText.Text = $"RAM: {mb:F0} MB";
    }

    private void SetStatus(
        string message,
        bool showProgress = false,
        bool indeterminate = false,
        double progressPercent = 0,
        bool cancellable = false)
    {
        StatusMessageText.Text = message;
        StatusProgressBar.IsVisible = showProgress;
        if (showProgress)
        {
            StatusProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate)
            {
                StatusProgressBar.Value = Math.Clamp(progressPercent, 0, 100);
            }
        }
        BtnCancelOperation.IsVisible = showProgress && cancellable;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int u = 0;
        while (val >= 1024 && u < units.Length - 1)
        {
            val /= 1024;
            u++;
        }
        return u <= 1 ? $"{val:F0} {units[u]}" : $"{val:F2} {units[u]}";
    }

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : string.Concat(s.AsSpan(0, maxLen), "…");
}
