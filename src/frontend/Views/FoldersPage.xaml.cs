using System.Diagnostics;
using Cleanup.Services;
using Cleanup.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Cleanup.Views;

public sealed partial class FoldersPage : Page
{
    private enum ViewMode { Folders, LargestFiles, FileTypes }

    private sealed record ScopeChoice(string? Path, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record BreadcrumbSegment(string Label, FolderScan.Node? Node)
    {
        public override string ToString() => Label;
    }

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
    private static string _engineLabel = "";
    private static int _skipped;
    private static bool _started;
    private static int _generation;
    private static long _lastProgressTick;

    private bool _choosingFolder;
    private bool _updatingScopeBox;
    private FolderScan.Column _column = FolderScan.Column.Size;
    private bool _descending = true;
    private ViewMode _mode = ViewMode.Folders;
    private string? _extensionFilter;
    private const int PageSize = 500;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CancellationTokenSource? _query;
    private FolderScan.Node[] _displayed = [];
    private int _maximum = PageSize;
    private int _renderedFolderCount = -1;

    public FoldersPage()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Treemap.TileClicked += OnTreemapTileClicked;
        Treemap.TileDoubleClicked += OnTreemapTileDoubleClicked;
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
        PopulateDriveChoices();
        if (_scanning) _refresh.Start();
        if (_started)
        {
            ShowRows();
            UpdateScanControls();
            return;
        }
        _started = true;
        // Start fast by scanning the selected drive (typically C:\) instead of blocking on every drive at once.
        string? initial = (DriveScopeBox.SelectedItem as ScopeChoice)?.Path;
        await StartScanAsync(initial);
    }

    private void PopulateDriveChoices()
    {
        _updatingScopeBox = true;
        try
        {
            var choices = new List<ScopeChoice>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is DriveType.Network or DriveType.CDRom or DriveType.NoRootDirectory) continue;
                if (!drive.IsReady) continue;
                string label;
                try
                {
                    ulong used = (ulong)Math.Max(0, drive.TotalSize - drive.TotalFreeSpace);
                    string vol = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "" : $" ({drive.VolumeLabel})";
                    label = $"{drive.Name}{vol} · {Ui.Size(used)} / {Ui.Size((ulong)Math.Max(0, drive.TotalSize))}";
                }
                catch (IOException)
                {
                    label = drive.Name;
                }
                choices.Add(new ScopeChoice(drive.RootDirectory.FullName, label));
            }
            choices.Add(new ScopeChoice(null, "This PC (All drives)"));

            if (_scanPath is not null && !choices.Any(c => string.Equals(c.Path, _scanPath, StringComparison.OrdinalIgnoreCase)))
                choices.Insert(0, new ScopeChoice(_scanPath, _scanPath));

            DriveScopeBox.ItemsSource = choices;
            int match = _started
                ? choices.FindIndex(c => string.Equals(c.Path, _scanPath, StringComparison.OrdinalIgnoreCase))
                : 0;
            DriveScopeBox.SelectedIndex = Math.Max(0, match);
        }
        finally { _updatingScopeBox = false; }
    }

    private async void OnDriveScopeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScopeBox || !_started || DriveScopeBox.SelectedItem is not ScopeChoice choice) return;
        if (string.Equals(choice.Path, _scanPath, StringComparison.OrdinalIgnoreCase)) return;
        await StartScanAsync(choice.Path);
    }

    private async void OnScanNowClick(object sender, RoutedEventArgs e)
    {
        string? target = (DriveScopeBox.SelectedItem as ScopeChoice)?.Path ?? _scanPath;
        await StartScanAsync(target);
    }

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
            {
                await StartScanAsync(folder.Path);
                PopulateDriveChoices();
            }
        }
        catch (Exception error) when (!AppClosing.Started)
        {
            ShowStatus($"Couldn't choose a scan folder: {error.Message}");
        }
        finally { _choosingFolder = false; }
    }

    private void OnStopScanClick(object sender, RoutedEventArgs e) => _scan?.Cancel();

    private void OnBackgroundClick(object sender, RoutedEventArgs e)
    {
        _background = BackgroundScanToggle.IsChecked == true;
        if (_background && !_scanning)
        {
            _ = StartScanAsync(_scanPath);
            return;
        }
        UpdateScanControls();
    }

    private void OnTreemapToggleClick(object sender, RoutedEventArgs e)
    {
        bool show = TreemapToggle.IsChecked == true;
        TreemapCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TreemapRowDef.Height = show ? new GridLength(216) : new GridLength(0);
    }

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        _mode = tag switch
        {
            "files" => ViewMode.LargestFiles,
            "types" => ViewMode.FileTypes,
            _ => ViewMode.Folders,
        };
        FoldersModeButton.IsChecked = _mode == ViewMode.Folders;
        FilesModeButton.IsChecked = _mode == ViewMode.LargestFiles;
        TypesModeButton.IsChecked = _mode == ViewMode.FileTypes;
        if (_mode != ViewMode.LargestFiles) ClearExtensionFilter(refresh: false);
        ShowRows();
    }

    private void OnFileTypeClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FileTypeRowViewModel row) return;
        _extensionFilter = row.Extension;
        ExtFilterText.Text = $"Type: {row.Extension}";
        ExtFilterChip.Visibility = Visibility.Visible;
        _mode = ViewMode.LargestFiles;
        FoldersModeButton.IsChecked = false;
        FilesModeButton.IsChecked = true;
        TypesModeButton.IsChecked = false;
        ShowRows();
    }

    private void OnClearExtFilterClick(object sender, RoutedEventArgs e) => ClearExtensionFilter(refresh: true);

    private void ClearExtensionFilter(bool refresh)
    {
        _extensionFilter = null;
        ExtFilterChip.Visibility = Visibility.Collapsed;
        if (refresh) ShowRows();
    }

    private void UpdateScanControls()
    {
        BackgroundScanToggle.IsChecked = _background;
        StopScanButton.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
        ProgressRow.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = _scanning;
        EngineBadge.Visibility = Ui.HasText(_engineLabel);
        EngineBadgeText.Text = _engineLabel;
        SkippedText.Visibility = _skipped > 0 ? Visibility.Visible : Visibility.Collapsed;
        SkippedText.Text = $"{_skipped:N0} {(_skipped == 1 ? "skipped" : "skipped")}";
        UpdateSelectionControls();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionControls();
        if (FolderList.SelectedItem is FolderRowViewModel row)
            Treemap.HighlightPath(row.Path);
    }

    private void UpdateSelectionControls()
    {
        if (ReviewButton is null || RecycleButton is null) return;
        ReviewButton.IsEnabled = ReviewFolderPath() is not null;
        string? selectedPath = (FolderList?.SelectedItem as FolderRowViewModel)?.Path;
        RecycleButton.IsEnabled = !string.IsNullOrWhiteSpace(selectedPath)
            && !IsDriveRoot(selectedPath)
            && !FolderScan.IsProtectedSystem(selectedPath);
    }

    private string? ReviewFolderPath() => FolderList?.SelectedItem is FolderRowViewModel row
        ? row.Node.IsFolder ? row.Path : Path.GetDirectoryName(row.Path)
        : _trail.LastOrDefault()?.FullPath ?? _scanPath;

    private void OnRowRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FolderRowViewModel row })
            FolderList.SelectedItem = row;
    }

    private void OnContextOpenClick(object sender, RoutedEventArgs e) => OnOpenClick(sender, e);

    private void OnContextCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (FolderList.SelectedItem is not FolderRowViewModel row) return;
        var pkg = new DataPackage();
        pkg.SetText(row.Path);
        Clipboard.SetContent(pkg);
    }

    private async void OnRecycleClick(object sender, RoutedEventArgs e)
    {
        if (FolderList.SelectedItem is not FolderRowViewModel row || XamlRoot is null) return;
        string targetPath = row.Path;
        if (IsDriveRoot(targetPath) || FolderScan.IsProtectedSystem(targetPath)) return;

        var confirm = new ContentDialog
        {
            Title = "Move to Recycle Bin?",
            Content = new StackPanel
            {
                Spacing = 8,
                MaxWidth = 440,
                Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = $"Move {(row.IsFolder ? "folder" : "file")} \"{row.Name}\" ({row.SizeText}) to the Windows Recycle Bin?",
                    },
                    new TextBlock
                    {
                        Text = targetPath,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                        Opacity = 0.72,
                        FontSize = 12,
                    },
                },
            },
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            AppEnvironment.EnsureChangesAllowed();
            nint hwnd = App.MainWindow is { } w ? WindowNative.GetWindowHandle(w) : 0;
            await Task.Run(() => DiskUsageAnalysis.SendToRecycleBin(targetPath, hwnd));
            RemoveNodeFromTree(row.Node);
            ShowRows(resetLimit: false);
        }
        catch (Exception error)
        {
            ShowStatus($"Couldn't recycle item: {error.Message}");
        }
    }

    private void RemoveNodeFromTree(FolderScan.Node node)
    {
        lock (_gate)
        {
            ulong size = node.Size;
            ulong allocated = node.Allocated ?? 0;
            node.Parent?.Children.Remove(node);
            for (FolderScan.Node? ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                ancestor.Size = ancestor.Size >= size ? ancestor.Size - size : 0;
                if (ancestor.Allocated is ulong a)
                    ancestor.Allocated = a >= allocated ? a - allocated : 0;
            }
            if (_root is not null && node.Parent is null)
                _root.Size = _root.Size >= size ? _root.Size - size : 0;
            _scopeChildren.Remove(node);
            _loaded.Remove(node);
        }
    }

    private async void OnReviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string target } || ReviewFolderPath() is not { } path
            || App.MainWindow is not MainWindow window) return;
        int generation = _generation;
        try
        {
            await Task.Run(() => FolderScan.ValidateSelectedFolder(path), AppClosing.Token);
            if (!AppClosing.Started && IsLoaded && generation == _generation)
                await window.OpenFolderPreviewAsync(target, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (IsLoaded && generation == _generation)
                ShowStatus($"Couldn't review this folder: {error.Message}");
        }
        catch (OperationCanceledException) when (AppClosing.Started) { }
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => GoBack();
    private void OnBackInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => args.Handled = GoBack();

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsXButton1Pressed) return;
        e.Handled = true;
        GoBack();
    }

    private void OnBreadcrumbClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is not BreadcrumbSegment segment) return;
        lock (_gate)
        {
            if (segment.Node is null)
            {
                _trail.Clear();
            }
            else
            {
                int idx = _trail.IndexOf(segment.Node);
                if (idx >= 0 && idx < _trail.Count - 1)
                    _trail.RemoveRange(idx + 1, _trail.Count - idx - 1);
            }
        }
        ShowRows();
    }

    private bool GoBack()
    {
        lock (_gate)
        {
            if (_trail.Count == 0) return false;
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
            lock (_gate) path = _trail.Count > 0 ? _trail[^1].FullPath : _scanPath;
        }
        if (string.IsNullOrWhiteSpace(path)) return;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = true };
        if (Directory.Exists(path)) start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(path));
        else start.Arguments = $"/select,\"{path}\"";
        try { Process.Start(start)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception error) { ShowStatus($"Couldn't open Explorer: {error.Message}"); }
    }

    private void OnLogClick(object sender, RoutedEventArgs e)
    {
        bool show = LogText.Visibility == Visibility.Collapsed;
        LogText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) RefreshLog();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ShowRows(debounce: true);

    private void OnShowMoreClick(object sender, RoutedEventArgs e)
    {
        _maximum += PageSize;
        ShowRows(resetLimit: false);
    }

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse(tag, out FolderScan.Column column)) return;
        if (_column == column) _descending = !_descending;
        else
        {
            _column = column;
            _descending = column is FolderScan.Column.Size or FolderScan.Column.Allocated;
        }
        ShowRows();
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FolderRowViewModel row) return;
        if (_mode == ViewMode.Folders && row.Node.IsFolder)
        {
            _trail.Add(row.Node);
            ShowRows();
        }
        else
        {
            Treemap.HighlightPath(row.Path);
        }
    }

    private void OnTreemapTileClicked(DiskUsageAnalysis.TreemapInput item)
    {
        if (FolderList.ItemsSource is FolderRowViewModel[] rows)
        {
            FolderRowViewModel? match = Array.Find(rows, r => string.Equals(r.Path, item.FullPath, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                FolderList.SelectedItem = match;
                FolderList.ScrollIntoView(match);
            }
        }
    }

    private void OnTreemapTileDoubleClicked(DiskUsageAnalysis.TreemapInput item)
    {
        if (item.Node is { IsFolder: true } folder)
        {
            if (_mode != ViewMode.Folders)
            {
                _mode = ViewMode.Folders;
                FoldersModeButton.IsChecked = true;
                FilesModeButton.IsChecked = false;
                TypesModeButton.IsChecked = false;
                ClearExtensionFilter(refresh: false);
            }
            _trail.Add(folder);
            ShowRows();
        }
        else if (!string.IsNullOrEmpty(item.FullPath))
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = true,
                Arguments = $"/select,\"{item.FullPath}\"",
            };
            try { Process.Start(start)?.Dispose(); } catch (Exception) { }
        }
    }

    private void ShowStatus(string message)
    {
        ProgressRow.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = _scanning;
        StatusText.Text = message;
    }

    // ---- Scanning engine (preserved NTFS MFT + Directory scan) ---------------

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
            _engineLabel = "";
            _trail.Clear();
            _loaded.Clear();
            _scopeChildren.Clear();
            _seen.Clear();
            _skipped = 0;
            _root = new FolderScan.Node { Name = path ?? "This PC", FullPath = path ?? "", IsFolder = true };
            _log.Clear();
            _log.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Scanning {path ?? "This PC"}");
        }
        _displayed = [];
        FolderList.ItemsSource = null;
        FileTypeList.ItemsSource = null;
        Treemap.SetItems([]);
        if (changedScope)
        {
            SearchBox.Text = "";
            ClearExtensionFilter(refresh: false);
        }
        _renderedFolderCount = -1;
        _scanning = true;
        if (IsLoaded) _refresh.Start();
        StatusText.Text = path is null ? "Looking for drives…" : $"Scanning {path}…";
        UpdateScanControls();
        ShowRows();
        RefreshLog();
        try
        {
            await Task.Run(() => ScanScope(path, scan.Token, generation), scan.Token);
            if (AppClosing.Started) return;
            Note(generation, "Scan finished");
        }
        catch (OperationCanceledException)
        {
            if (AppClosing.Started) return;
            Note(generation, "Scan cancelled");
        }
        catch (Exception error)
        {
            if (AppClosing.Started) return;
            Note(generation, $"Scan stopped: {error.GetType().Name}: {error.Message}");
            Post(() => ShowStatus($"Scan stopped. {error.Message}"));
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
                    page.UpdateScanControls();
                    page.WriteLog();
                    page.ShowRows(resetLimit: false);
                    page.RefreshLog();
                }
            }
            if (ReferenceEquals(_scan, scan)) _scan = null;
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
                    if (scan is not null)
                    {
                        _engineLabel = "NTFS fast scan";
                        Post(UpdateScanControls);
                    }
                    else if (unavailable is not null)
                    {
                        Note(generation, $"{root} fast NTFS scan unavailable: {unavailable}. Using directory scan.");
                    }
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
        if (scan is null)
        {
            if (string.IsNullOrEmpty(_engineLabel))
            {
                _engineLabel = App.IsAdministrator ? "Directory scan" : "Directory scan · Run as admin for NTFS speed";
                Post(UpdateScanControls);
            }
            scan = FolderScan.Read(root, cancel, path => ReportProgress(generation, path), folder => QueueFolder(generation, folder),
                scoped ? child => QueueChild(generation, child) : null);
        }
        lock (_gate)
        {
            if (generation != _generation) return;
            _log.AddRange(scan.Log);
            _skipped += scan.Skipped;
        }
        Post(() =>
        {
            if (generation != _generation || _page is not { } page) return;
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
            if (generation != _generation || _root is null) return;
            if (string.Equals(folder.FullPath, _scanPath, StringComparison.OrdinalIgnoreCase) || !_seen.Add(folder.FullPath))
                return;
            _loaded.Add(folder);
            // Only a scan's own root has no parent, and drive scans start at the drive root.
            if (_scanPath is null && folder.Parent is null)
                _root.Size += folder.Size;
        }
    }

    private void RefreshDuringScan()
    {
        if (AppClosing.Started || !_scanning || _query is not null || _trail.Count != 0) return;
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
            if (ReferenceEquals(_page, page) && !AppClosing.Started) action();
        });
    }

    private void ReportProgress(int generation, string path)
    {
        long now = Environment.TickCount64;
        if (now - _lastProgressTick < 250) return;
        _lastProgressTick = now;
        Post(() =>
        {
            if (generation == _generation && _page is { } page)
                page.StatusText.Text = path;
        });
    }

    // ---- Rendering views & treemap -------------------------------------------

    private void ShowRows(bool resetLimit = true, bool debounce = false)
    {
        if (resetLimit) _maximum = PageSize;
        _query?.Cancel();
        if (AppClosing.Started || !IsLoaded || _root is null) return;
        var query = CancellationTokenSource.CreateLinkedTokenSource(AppClosing.Token);
        _query = query;
        _ = ShowRowsAsync(query, debounce);
    }

    private async Task ShowRowsAsync(CancellationTokenSource query, bool debounce)
    {
        try
        {
            CancellationToken cancel = query.Token;
            if (debounce) await Task.Delay(100, cancel);

            FolderScan.Node? scope = _trail.Count > 0 ? _trail[^1] : null;
            string filter = SearchBox.Text.Trim();
            FolderScan.Column column = _column;
            bool descending = _descending;
            int maximum = _maximum;
            int generation = _generation;
            ViewMode mode = _mode;
            string? extFilter = _extensionFilter;

            FolderScan.Node[] completed = [];
            FolderScan.Node[] analysisRoots = [];
            ulong scopeSize = scope?.Size ?? 0;
            int published = 0;

            lock (_gate)
            {
                published = _loaded.Count + _scopeChildren.Count;
                if (scope is null)
                {
                    completed = _scanPath is null ? _loaded.ToArray()
                        : filter.Length == 0 ? _scopeChildren.ToArray()
                        : _loaded.Concat(_scopeChildren.Where(child => !child.IsFolder)).ToArray();
                    analysisRoots = _scanPath is null
                        ? _loaded.Where(n => n.Parent is null).ToArray()
                        : _scopeChildren.ToArray();
                    scopeSize = _root?.Size ?? 0;
                }
                else
                {
                    analysisRoots = [scope];
                }
            }

            UpdateBreadcrumb();

            if (mode == ViewMode.FileTypes)
            {
                DiskUsageAnalysis.FileTypeSummary[] types = await Task.Run(
                    () => DiskUsageAnalysis.SummarizeFileTypes(analysisRoots, filter, cancel), cancel);
                if (cancel.IsCancellationRequested || generation != _generation || !IsLoaded) return;

                NodesHeader.Visibility = Visibility.Collapsed;
                FolderList.Visibility = Visibility.Collapsed;
                TypesHeader.Visibility = Visibility.Visible;
                FileTypeList.Visibility = Visibility.Visible;
                ShowMoreButton.Visibility = Visibility.Collapsed;

                FileTypeList.ItemsSource = Array.ConvertAll(types, static s => new FileTypeRowViewModel(s));
                CountText.Text = $"{types.Length:N0} file types · {Ui.Size(scopeSize)}";

                Treemap.SetItems(types.Select(t => new DiskUsageAnalysis.TreemapInput(
                    t.Extension, "", t.TotalBytes, IsFolder: false, t.ColorArgb, Node: null)).ToArray());
                BackButton.IsEnabled = scope is not null;
                UpdateSelectionControls();
                return;
            }

            NodesHeader.Visibility = Visibility.Visible;
            FolderList.Visibility = Visibility.Visible;
            TypesHeader.Visibility = Visibility.Collapsed;
            FileTypeList.Visibility = Visibility.Collapsed;

            FolderScan.SearchResult rows = mode == ViewMode.LargestFiles
                ? await Task.Run(() => DiskUsageAnalysis.FindLargestFiles(analysisRoots, filter, extFilter, maximum, cancel), cancel)
                : await Task.Run(() => FolderScan.Find(completed, scope, filter, column, descending, maximum, cancel), cancel);

            if (cancel.IsCancellationRequested || generation != _generation || !IsLoaded) return;
            if (scope is null) _renderedFolderCount = published;

            ulong basis = scopeSize > 0 ? scopeSize : (ulong)rows.Nodes.Sum(n => (decimal)n.Size);
            if (!_displayed.SequenceEqual(rows.Nodes))
            {
                FolderScan.Node? selected = (FolderList.SelectedItem as FolderRowViewModel)?.Node;
                var items = Array.ConvertAll(rows.Nodes, node => new FolderRowViewModel(node, basis));
                FolderList.ItemsSource = items;
                if (selected is not null)
                    FolderList.SelectedItem = Array.Find(items, row => ReferenceEquals(row.Node, selected));
                _displayed = rows.Nodes;
            }

            // Update interactive treemap for the visible items
            Treemap.SetItems(rows.Nodes
                .Where(n => n.Size > 0)
                .Take(100)
                .Select(n => new DiskUsageAnalysis.TreemapInput(
                    n.Name,
                    n.FullPath,
                    n.Size,
                    n.IsFolder,
                    DiskUsageAnalysis.FolderColor(n),
                    n))
                .ToArray(), (FolderList.SelectedItem as FolderRowViewModel)?.Path);

            string itemWord = mode == ViewMode.LargestFiles ? "files" : "items";
            CountText.Text = rows.Nodes.Length < rows.Total
                ? $"Showing {rows.Nodes.Length:N0} of {rows.Total:N0} {itemWord} · {Ui.Size(scopeSize)}"
                : $"{rows.Total:N0} {itemWord} · {Ui.Size(scopeSize)}";
            ShowMoreButton.Visibility = rows.Nodes.Length < rows.Total ? Visibility.Visible : Visibility.Collapsed;
            BackButton.IsEnabled = scope is not null;
            UpdateSelectionControls();
            NameSort.Content = Header(FolderScan.Column.Name, "Name");
            SizeSort.Content = Header(FolderScan.Column.Size, "Size");
            AllocatedSort.Content = Header(FolderScan.Column.Allocated, "Size on disk");
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!AppClosing.Started && ReferenceEquals(_query, query) && IsLoaded)
                ShowStatus($"Couldn't load folder results: {error.Message}");
        }
        finally
        {
            if (ReferenceEquals(_query, query)) _query = null;
            query.Dispose();
        }
    }

    private void UpdateBreadcrumb()
    {
        var crumbs = new List<BreadcrumbSegment> { new(_scanPath ?? "This PC", null) };
        lock (_gate)
        {
            foreach (FolderScan.Node node in _trail)
                crumbs.Add(new BreadcrumbSegment(node.Name, node));
        }
        PathBreadcrumb.ItemsSource = crumbs;
    }

    private string Header(FolderScan.Column column, string label) =>
        _column == column ? $"{label} {(_descending ? "↓" : "↑")}" : label;

    private void Note(int generation, string line)
    {
        lock (_gate)
        {
            if (generation == _generation)
                _log.Add($"{DateTime.Now:HH:mm:ss} {line}");
        }
    }

    private void RefreshLog()
    {
        if (LogText.Visibility != Visibility.Visible) return;
        string[] lines;
        lock (_gate) lines = _log.ToArray();
        LogText.Text = string.Join(Environment.NewLine, lines);
    }

    private void WriteLog()
    {
        try
        {
            string directory = AppEnvironment.LocalStateDirectory;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "folder-scan.log");
            string[] lines;
            lock (_gate)
            {
                string listed = $"Log file: {path}";
                if (!_log.Contains(listed)) _log.Add(listed);
                lines = _log.ToArray();
            }
            File.WriteAllLines(path, lines);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate) _log.Add($"{DateTime.Now:HH:mm:ss} Could not write the scan log: {error.Message}");
        }
    }
}
