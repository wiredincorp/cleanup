using System.Diagnostics;
using Cleanup.Services;
using Cleanup.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Cleanup.Views;

public sealed partial class FoldersPage : Page
{
    private static readonly object _gate = new();
    private static readonly List<FolderScan.Node> _loaded = new();
    private static readonly List<FolderScan.Node> _scopeChildren = new();
    private static readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> _log = new();
    private readonly List<FolderScan.Node> _trail = new();
    private static CancellationTokenSource? _scan;
    private static FolderScan.Node? _root;
    private static FoldersPage? _page;
    private static bool _scanning;
    private static bool _background;
    private static string? _scanPath;
    private static int _skipped;
    private bool _choosingFolder;
    private FolderScan.Column _column = FolderScan.Column.Size;
    private bool _descending = true;
    private static bool _started;
    private static int _generation;
    private static long _lastProgressTick;
    private const int PageSize = 1_000;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CancellationTokenSource? _query;
    private FolderScan.Node[] _displayed = [];
    private int _maximum = PageSize;
    private int _renderedFolderCount = -1;

    public FoldersPage()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _refresh.Stop();
            _query?.Cancel();
        };
        _refresh.Tick += (_, _) => RefreshDuringScan();
        _page = this;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _page = this;
        if (_scanning)
            _refresh.Start();
        if (_started)
        {
            ShowRows();
            Progress.IsIndeterminate = _scanning;
            UpdateScanControls();
            return;
        }
        _started = true;
        await StartScanAsync(null);
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await StartScanAsync(_scanPath);

    private async void OnScanPcClick(object sender, RoutedEventArgs e) => await StartScanAsync(null);

    private async void OnChooseScanFolderClick(object sender, RoutedEventArgs e)
    {
        if (_choosingFolder || App.MainWindow is not { } window) return;
        _choosingFolder = true;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            if (await picker.PickSingleFolderAsync() is { } folder && IsLoaded && !AppClosing.Started)
                await StartScanAsync(folder.Path);
        }
        catch (Exception error) when (!AppClosing.Started)
        {
            StatusText.Text = $"Couldn't choose a scan folder: {error.Message}";
        }
        finally { _choosingFolder = false; }
    }

    private async void OnScanSelectionClick(object sender, RoutedEventArgs e)
    {
        if (ReviewFolderPath() is { } path) await StartScanAsync(path);
    }

    private void OnStopScanClick(object sender, RoutedEventArgs e) => _scan?.Cancel();

    private void OnBackgroundClick(object sender, RoutedEventArgs e)
    {
        _background = BackgroundScanButton.IsChecked;
        if (_background && !_scanning)
        {
            _ = StartScanAsync(_scanPath);
            return;
        }
        UpdateScanControls();
    }

    private void UpdateScanControls()
    {
        BackgroundScanButton.IsChecked = _background;
        StopScanItem.IsEnabled = _scanning;
        ScanNote.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
        ScanNote.Text = _background ? "Scanning in the background. Other pages stay usable." : "This may take a minute.";
        SkippedText.Visibility = _skipped > 0 ? Visibility.Visible : Visibility.Collapsed;
        SkippedText.Text = $"{_skipped:N0} {(_skipped == 1 ? "item skipped" : "items skipped")} · See Scan log for paths and reasons.";
        UpdateSelectionControls();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionControls();

    private void UpdateSelectionControls()
    {
        if (ReviewButton is null || ScanSelectionItem is null) return;
        bool hasFolder = ReviewFolderPath() is not null;
        ReviewButton.IsEnabled = hasFolder;
        ScanSelectionItem.IsEnabled = hasFolder;
    }

    private string? ReviewFolderPath() => FolderList?.SelectedItem is FolderRowViewModel row
        ? row.Node.IsFolder ? row.Path : null
        : _trail.LastOrDefault()?.FullPath ?? _scanPath;

    private async void OnReviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string target } || ReviewFolderPath() is not { } path
            || App.MainWindow is not MainWindow window) return;
        int generation = _generation;
        try
        {
            await Task.Run(() => FolderScan.ValidateSelectedFolder(path), AppClosing.Token);
            if (!AppClosing.Started && IsLoaded && generation == _generation && ReviewFolderPath() == path)
                await window.OpenFolderPreviewAsync(target, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (IsLoaded && generation == _generation)
                StatusText.Text = $"Couldn't review this folder: {error.Message}";
        }
        catch (OperationCanceledException) when (AppClosing.Started) { }
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => GoBack();

    private void OnBackInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = GoBack();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsXButton1Pressed)
        {
            return;
        }
        e.Handled = true;
        GoBack();
    }

    private bool GoBack()
    {
        lock (_gate)
        {
            if (_trail.Count == 0)
            {
                return false;
            }
            _trail.RemoveAt(_trail.Count - 1);
        }
        ShowRows();
        return true;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        string? path = (FolderList.SelectedItem as FolderRowViewModel)?.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            lock (_gate)
            {
                path = _trail.Count > 0 ? _trail[^1].FullPath : _scanPath;
            }
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        // Start Explorer from the Windows folder, never from the search path.
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = true };
        if (Directory.Exists(path)) start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(path));
        else start.Arguments = $"/select,\"{path}\"";
        try { Process.Start(start)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception error) { StatusText.Text = $"Couldn't open Explorer: {error.Message}"; }
    }

    private void OnLogClick(object sender, RoutedEventArgs e)
    {
        bool show = LogText.Visibility == Visibility.Collapsed;
        LogText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            RefreshLog();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ShowRows(debounce: true);

    private void OnShowMoreClick(object sender, RoutedEventArgs e)
    {
        _maximum += PageSize;
        ShowRows(resetLimit: false);
    }

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag || !Enum.TryParse(tag, out FolderScan.Column column))
        {
            return;
        }
        if (_column == column)
        {
            _descending = !_descending;
        }
        else
        {
            _column = column;
            _descending = column is FolderScan.Column.Size or FolderScan.Column.Allocated;
        }
        ShowRows();
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FolderRowViewModel { Node.IsFolder: true } row)
        {
            return;
        }
        _trail.Add(row.Node);
        ShowRows();
    }

    private async Task StartScanAsync(string? path)
    {
        _scan?.Cancel();
        var scan = CancellationTokenSource.CreateLinkedTokenSource(AppClosing.Token);
        _scan = scan;
        int generation = ++_generation;
        bool changedScope = !string.Equals(_scanPath, path, StringComparison.OrdinalIgnoreCase);
        lock (_gate)
        {
            _scanPath = path;
            _trail.Clear();
            _loaded.Clear();
            _scopeChildren.Clear();
            _seen.Clear();
            _skipped = 0;
            _root = new FolderScan.Node { Name = "This PC", FullPath = "", IsFolder = true };
            _log.Clear();
            _log.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Scanning {path ?? "This PC"}");
        }
        _displayed = [];
        FolderList.ItemsSource = null;
        if (changedScope) SearchBox.Text = "";
        _renderedFolderCount = -1;
        Progress.IsIndeterminate = true;
        _scanning = true;
        if (IsLoaded)
            _refresh.Start();
        StatusText.Text = path is null ? "Looking for drives" : "Scanning folder";
        UpdateScanControls();
        ShowRows();
        RefreshLog();
        try
        {
            await Task.Run(() => ScanScope(path, scan.Token, generation), scan.Token);
            if (AppClosing.Started) return;
            Note(generation, "Scan finished");
            if (generation == _generation && _page is { } finished)
                finished.StatusText.Text = "Scan finished";
        }
        catch (OperationCanceledException)
        {
            if (AppClosing.Started) return;
            Note(generation, "Scan cancelled");
            if (generation == _generation && _page is { } cancelled)
                cancelled.StatusText.Text = "Scan cancelled. Results may be incomplete.";
        }
        catch (Exception error)
        {
            if (AppClosing.Started) return;
            Note(generation, $"Scan stopped: {error.GetType().Name}: {error.Message}");
            if (generation == _generation && _page is { } stopped)
            {
                stopped.StatusText.Text = $"Scan stopped. {error.Message}";
            }
        }
        finally
        {
            if (generation == _generation && !AppClosing.Started)
            {
                _scanning = false;
                _background = false;
                if (_page is { } page)
                {
                    page._refresh.Stop();
                    page.Progress.IsIndeterminate = false;
                    page.UpdateScanControls();
                    page.WriteLog();
                    page.ShowRows(resetLimit: false);
                    page.RefreshLog();
                }
            }
            if (ReferenceEquals(_scan, scan))
                _scan = null;
            scan.Dispose();
        }
    }

    private void ScanScope(string? path, CancellationToken cancel, int generation)
    {
        if (path is not null)
        {
            FolderScan.ValidateSelectedFolder(path);
            DriveInfo? drive = IsDriveRoot(path) && Path.GetPathRoot(path)?.Length == 3 ? new DriveInfo(path) : null;
            ReadScope(path, drive, cancel, generation, scoped: true);
            return;
        }

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            cancel.ThrowIfCancellationRequested();
            if (drive.DriveType is DriveType.Network or DriveType.CDRom or DriveType.NoRootDirectory)
            {
                RecordSkippedDrive(generation, $"{drive.Name} skipped ({drive.DriveType})");
                continue;
            }
            if (!drive.IsReady)
            {
                RecordSkippedDrive(generation, $"{drive.Name} skipped (not ready)");
                continue;
            }
            try
            {
                Note(generation, $"{drive.Name} Windows reports {drive.TotalSize - drive.TotalFreeSpace} bytes used of {drive.TotalSize}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Note(generation, $"{drive.Name} size could not be read: {error.Message}");
            }

            ReadScope(drive.RootDirectory.FullName, drive, cancel, generation, scoped: false);
        }
    }

    private void ReadScope(string root, DriveInfo? drive, CancellationToken cancel, int generation, bool scoped)
    {
        FolderScan.Result? scan = null;
        if (App.IsAdministrator && drive?.DriveType == DriveType.Fixed)
        {
            try
            {
                if (drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    scan = FolderScan.TryReadNtfs(root, cancel, status => ReportProgress(generation, status),
                        folder => QueueFolder(generation, folder), out string? unavailable);
                    if (unavailable is not null)
                        Note(generation, $"{root} fast NTFS scan unavailable: {unavailable}. Using directory scan.");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Note(generation, $"{root} file system could not be read: {error.Message}");
            }
        }
        if (scan is not null && scoped)
        {
            foreach (FolderScan.Node child in scan.Root.Children)
            {
                cancel.ThrowIfCancellationRequested();
                QueueChild(generation, child);
            }
        }
        scan ??= FolderScan.Read(root, cancel, path => ReportProgress(generation, path), folder => QueueFolder(generation, folder),
            scoped ? child => QueueChild(generation, child) : null);
        lock (_gate)
        {
            if (generation != _generation) return;
            _log.AddRange(scan.Log);
            _skipped += scan.Skipped;
        }
        Post(() =>
        {
            if (generation != _generation || _page is not { } page) return;
            page.StatusText.Text = $"Finished {root}";
            page.UpdateScanControls();
            page.RefreshLog();
        });
    }

    private void RecordSkippedDrive(int generation, string message)
    {
        lock (_gate)
        {
            if (generation != _generation) return;
            _log.Add($"{DateTime.Now:HH:mm:ss} {message}");
            _skipped++;
        }
    }

    private void QueueChild(int generation, FolderScan.Node child)
    {
        lock (_gate)
        {
            if (generation != _generation || _root is null) return;
            _scopeChildren.Add(child);
            _root.Size += child.Size;
        }
    }

    private void QueueFolder(int generation, FolderScan.Node folder)
    {
        lock (_gate)
        {
            if (generation != _generation || _root is null)
            {
                return;
            }
            if (string.Equals(folder.FullPath, _scanPath, StringComparison.OrdinalIgnoreCase) || !_seen.Add(folder.FullPath))
            {
                return;
            }
            _loaded.Add(folder);
            if (_scanPath is null && IsDriveRoot(folder.FullPath))
            {
                _root.Size += folder.Size;
            }
        }
    }

    private void RefreshDuringScan()
    {
        if (AppClosing.Started || !_scanning || _query is not null || _trail.Count != 0)
            return;
        int available;
        lock (_gate) available = _loaded.Count + _scopeChildren.Count;
        if (available != _renderedFolderCount)
            ShowRows(resetLimit: false);
    }

    private static bool IsDriveRoot(string path)
    {
        string? root = Path.GetPathRoot(path);
        return root is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(root),
            Path.TrimEndingDirectorySeparator(path),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void Post(Action action)
    {
        FoldersPage? page = _page;
        page?.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_page, page) && !AppClosing.Started)
            {
                action();
            }
        });
    }

    private void ReportProgress(int generation, string path)
    {
        long now = Environment.TickCount64;
        if (now - _lastProgressTick < 250)
        {
            return;
        }
        _lastProgressTick = now;
        Post(() =>
        {
            if (generation == _generation && _page is { } page)
            {
                page.StatusText.Text = path;
            }
        });
    }

    private void ShowRows(bool resetLimit = true, bool debounce = false)
    {
        if (resetLimit)
            _maximum = PageSize;
        _query?.Cancel();
        if (AppClosing.Started || !IsLoaded || _root is null)
            return;
        var query = CancellationTokenSource.CreateLinkedTokenSource(AppClosing.Token);
        _query = query;
        _ = ShowRowsAsync(query, debounce);
    }

    private async Task ShowRowsAsync(CancellationTokenSource query, bool debounce)
    {
        try
        {
            CancellationToken cancel = query.Token;
            if (debounce)
                await Task.Delay(100, cancel);

            FolderScan.Node? scope = _trail.Count > 0 ? _trail[^1] : null;
            string filter = SearchBox.Text.Trim();
            FolderScan.Column column = _column;
            bool descending = _descending;
            int maximum = _maximum;
            int generation = _generation;
            FolderScan.Node[] completed = [];
            ulong size = scope?.Size ?? 0;
            int published = 0;
            if (scope is null)
            {
                lock (_gate)
                {
                    published = _loaded.Count + _scopeChildren.Count;
                    completed = _scanPath is null ? _loaded.ToArray()
                        : filter.Length == 0 ? _scopeChildren.ToArray()
                        : _loaded.Concat(_scopeChildren.Where(child => !child.IsFolder)).ToArray();
                    size = _root?.Size ?? 0;
                }
            }

            FolderScan.SearchResult rows = await Task.Run(
                () => FolderScan.Find(completed, scope, filter, column, descending, maximum, cancel), cancel);
            if (cancel.IsCancellationRequested || generation != _generation || !IsLoaded)
                return;

            if (scope is null)
                _renderedFolderCount = published;
            if (!_displayed.SequenceEqual(rows.Nodes))
            {
                FolderScan.Node? selected = (FolderList.SelectedItem as FolderRowViewModel)?.Node;
                var items = Array.ConvertAll(rows.Nodes, static node => new FolderRowViewModel(node));
                FolderList.ItemsSource = items;
                if (selected is not null)
                    FolderList.SelectedItem = Array.Find(items, row => ReferenceEquals(row.Node, selected));
                _displayed = rows.Nodes;
            }

            LocationText.Text = scope?.FullPath ?? _scanPath ?? "This PC";
            CountText.Text = rows.Nodes.Length < rows.Total
                ? $"Showing {rows.Nodes.Length:N0} of {rows.Total:N0} items"
                : $"{rows.Total:N0} {(rows.Total == 1 ? "item" : "items")}";
            if (filter.Length == 0)
                CountText.Text += $" \u00b7 {Ui.Size(size)}";
            ShowMoreButton.Visibility = rows.Nodes.Length < rows.Total ? Visibility.Visible : Visibility.Collapsed;
            BackButton.IsEnabled = scope is not null;
            UpdateSelectionControls();
            NameSort.Content = Header(FolderScan.Column.Name, "Name");
            PathSort.Content = Header(FolderScan.Column.Path, "Path");
            SizeSort.Content = Header(FolderScan.Column.Size, "Size");
            AllocatedSort.Content = Header(FolderScan.Column.Allocated, "Size on disk");
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!AppClosing.Started && ReferenceEquals(_query, query) && IsLoaded)
                StatusText.Text = $"Couldn't load folder results: {error.Message}";
        }
        finally
        {
            if (ReferenceEquals(_query, query))
                _query = null;
            query.Dispose();
        }
    }

    private string Header(FolderScan.Column column, string label) =>
        _column == column ? $"{label} {(_descending ? "↓" : "↑")}" : label;

    private void Note(int generation, string line)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                _log.Add($"{DateTime.Now:HH:mm:ss} {line}");
            }
        }
    }

    private void RefreshLog()
    {
        if (LogText.Visibility != Visibility.Visible)
        {
            return;
        }
        string[] lines;
        lock (_gate)
        {
            lines = _log.ToArray();
        }
        LogText.Text = string.Join(Environment.NewLine, lines);
    }

    private void WriteLog()
    {
        string[] lines;
        lock (_gate)
        {
            lines = _log.ToArray();
        }
        try
        {
            string directory = AppEnvironment.LocalStateDirectory;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "folder-scan.log");
            lock (_gate)
            {
                string listed = $"Log file: {path}";
                if (!_log.Contains(listed))
                {
                    _log.Add(listed);
                }
                lines = _log.ToArray();
            }
            File.WriteAllLines(path, lines);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate)
            {
                _log.Add($"{DateTime.Now:HH:mm:ss} Could not write the scan log: {error.Message}");
            }
        }
    }
}
