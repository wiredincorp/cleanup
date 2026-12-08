using System.Diagnostics;
using System.Globalization;
using Cleanup.Interop;
using Cleanup.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Cleanup.Views;

public sealed record SkippedSummary(string Name, string Folder, string Reason);

public sealed class MediaReviewRow(PlannedOperation primary, PlannedOperation[] companions, string? keeper)
{
    public PlannedOperation Primary { get; } = primary;
    public PlannedOperation[] Files { get; } = [primary, .. companions];
    public string DateNote => Primary.DateSource switch
    {
        "metadata" => $"Taken {Primary.Captured}",
        "name" => $"Date from name {Primary.Captured}",
        _ => $"No date taken · Modified {Primary.Modified}",
    };
    public string CompanionNote => Files.Length == 1 ? "" :
        $"+ {string.Join(", ", Files.Skip(1).Select(file => file.FileName))}";
    public string KeeperNote => keeper is null ? "" : $"Matches {keeper}";
    public string DestinationName => Path.GetFileName(Primary.Destination);
    public string RenameNote => Primary.FileName == DestinationName ? "" : $"Save as {DestinationName}";
    public string Size => Ui.Size((ulong)Files.Sum(file => (decimal)file.SizeBytes));
    public override string ToString() => $"{Primary.FileName}, {Primary.DestinationFolder} {CompanionNote} {KeeperNote}".TrimEnd();
}

/// <summary>
/// One month of media, newest first. A grouped CollectionViewSource shows it with a
/// section header, like a phone photo library.
/// </summary>
public sealed class MediaMonthGroup(string key, string title, IEnumerable<MediaGalleryItem> items) : List<MediaGalleryItem>(items)
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public string CountText => Count == 1 ? "1 item" : $"{Count:N0} items";
}

/// <summary>Whether the sort plan for a gallery item is still being read, ready, or unavailable.</summary>
public enum MediaPlanState { Pending, Ready, Unavailable }

public sealed partial class MediaGalleryItem : ObservableObject
{
    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public required string RelativeFolder { get; init; }
    public required string Extension { get; init; }
    public required ulong SizeBytes { get; init; }
    public required DateTime ModifiedLocal { get; init; }
    public required bool IsVideo { get; init; }

    /// <summary>Date taken when known, otherwise last modified. Orders and groups the gallery.</summary>
    public DateTime SortDate { get; set; }

    /// <summary>
    /// The planned move for this item. The gallery shows as soon as the folder is
    /// listed; this arrives once dates are read, so every dependent label updates.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSort), nameof(IsDuplicate), nameof(SizeText), nameof(CompanionNote),
        nameof(KeeperNote), nameof(RenameNote), nameof(StatusBadgeText), nameof(DestinationOrStatusLabel),
        nameof(RouteLine), nameof(DateLine), nameof(ShortDateText), nameof(CompactCheckVisible))]
    public partial MediaReviewRow? PlanRow { get; set; }

    /// <summary>
    /// Compact tiles stay clean: the checkbox shows on hover, and stays visible on a
    /// photo the user excluded so the exclusion can be seen at a glance.
    /// </summary>
    public bool CompactCheckVisible => CanSort && (IsPointerOver || !IsSelectedForSort);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompactCheckVisible))]
    public partial bool IsPointerOver { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText), nameof(DestinationOrStatusLabel))]
    public partial MediaPlanState PlanState { get; set; }

    public bool CanSort => PlanRow is not null;
    public bool IsDuplicate => PlanRow?.Primary.Kind == "duplicate";
    public string PlaceholderGlyph => IsVideo ? "\uE714" : "\uE8B9";
    public string SizeText => PlanRow?.Size ?? Ui.Size(SizeBytes);
    public string FolderDisplay => string.IsNullOrEmpty(RelativeFolder) ? "Root folder" : RelativeFolder;
    public string CompanionNote => PlanRow?.CompanionNote ?? "";
    public string KeeperNote => PlanRow?.KeeperNote ?? "";
    public string RenameNote => PlanRow?.RenameNote ?? "";

    public string StatusBadgeText => PlanState != MediaPlanState.Ready ? ""
        : IsDuplicate ? "Duplicate" : CanSort ? "To sort" : "Organized";

    public string DestinationOrStatusLabel => PlanState switch
    {
        MediaPlanState.Pending => "Checking date\u2026",
        MediaPlanState.Unavailable => "Browse only",
        _ => PlanRow?.Primary.DestinationFolder ?? "Already organized",
    };

    public string RouteLine => PlanRow is not null
        ? $"\u2192 {PlanRow.Primary.DestinationFolder}"
        : FolderDisplay;

    public string DateLine => PlanRow is not null
        ? PlanRow.DateNote
        : ModifiedLocal > DateTime.MinValue ? $"Modified {ModifiedLocal:yyyy-MM-dd}" : "Unknown date";

    public string ShortDateText => PlanRow?.Primary.Captured
        ?? (ModifiedLocal > DateTime.MinValue ? ModifiedLocal.ToString("yyyy-MM-dd") : "");

    internal bool ThumbnailRequested { get; set; }
    internal CancellationTokenSource? ThumbnailLoad { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompactCheckVisible))]
    public partial bool IsSelectedForSort { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    public partial ImageSource? Thumbnail { get; set; }

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>Gallery tiles are announced by name to screen readers.</summary>
    public override string ToString() => FileName;
}

/// <summary>
/// Photos and Videos workspace: visual thumbnail gallery, subfolder discovery,
/// in-app photo lightbox and native video playback, plus safe preview-first date sorting.
/// </summary>
public sealed partial class MediaSortView : UserControl
{
    private static readonly string[] DateKinds = ["yearMonth", "year", "month", "yearMonthDay"];
    private static readonly string[] DateKindNames = ["Year / Month", "Year", "Month", "Year / Month / Day"];

    private sealed record FolderFilterOption(string? RelativePath, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record StatusFilterOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private string _media = "photos";
    private OrganizePlan? _plan;
    private MediaLibraryScanner.ScanSnapshot? _snapshot;
    private List<MediaGalleryItem> _allItems = [];
    private MediaGalleryItem[] _filteredItems = [];
    private KnownLocations? _locations;
    private string? _source;
    private string? _lastBatchId;
    private string? _lastFolder;
    private bool _busy;
    private bool _choosingFolder;
    private bool _dialogOpen;
    private bool _updatingFilters;
    private object? _boundView;
    private string _groupSignature = "";
    private CancellationTokenSource? _cancellation;
    // Dates are read in the background after the gallery is shown. A newer
    // folder, filter or option change bumps the generation and drops stale results.
    private CancellationTokenSource? _planCts;
    private Task? _planTask;
    private int _previewGeneration;
    private bool _planning;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _viewerCts;
    private string _collisionHandling = "ask";
    private string _destination = "";

    private int _viewerIndex = -1;
    private MediaPlayer? _mediaPlayer;
    private MediaSource? _activeMediaSource;

    private static string DateFolders => DateKinds.Contains(SettingsService.Current.MediaDateFolders)
        ? SettingsService.Current.MediaDateFolders : "yearMonth";
    private bool MixMedia => IsVideos ? SettingsService.Current.VideosIncludePhotos : SettingsService.Current.PhotosIncludeVideos;
    private string MediaFilter => MixMedia ? "photosAndVideos" : _media;

    public MediaSortView()
    {
        InitializeComponent();
        foreach (UIElement step in new UIElement[] { StartPanel, PreviewPanel, DonePanel }) Motion.ShowHide(step, rise: 14);
        ApplyMedia();
        // The grid's ScrollViewer handles the wheel first, so listen to handled events too.
        CompactGrid.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnGalleryWheel), true);
        _tileSizeSave = DispatcherQueue.CreateTimer();
        _tileSizeSave.Interval = TimeSpan.FromMilliseconds(600);
        _tileSizeSave.IsRepeating = false;
        _tileSizeSave.Tick += (_, _) => SaveTileSize();
        // Wired after setup: the slider raises ValueChanged while XAML assigns its range.
        TileSizeSlider.ValueChanged += OnTileSizeChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _tileSizeSave;

    /// <summary>"photos" or "videos".</summary>
    public string Media
    {
        get => _media;
        set { _media = value == "videos" ? "videos" : "photos"; ApplyMedia(); }
    }

    private bool IsVideos => _media == "videos";
    private static string Files(int count) => $"{count:N0} {(count == 1 ? "file" : "files")}";
    private string MediaLabel => MixMedia ? "photos and videos" : IsVideos ? "videos" : "photos";

    private void ApplyMedia()
    {
        TitleText.Text = IsVideos ? "Videos" : "Photos";
        StartIcon.Glyph = PreviewIcon.Glyph = TidyIcon.Glyph = IsVideos ? "\uE714" : "\uE8B9";
        LibraryLink.Content = LibraryMenuItem.Text = IsVideos ? "Videos" : "Pictures";
        SubfoldersCheck.IsChecked = SubfoldersMenuItem.IsChecked = SettingsService.Current.MediaIncludeSubfolders;
        ApplyLayoutButtons();
        string folders = DateFolders switch
        {
            "year" => "year folders",
            "month" => "month folders",
            "yearMonthDay" => "year, month and day folders",
            _ => "year and month folders",
        };
        string action = IsVideos ? "Browse, play, and organize" : "Browse, preview, and organize";
        string scope = SettingsService.Current.MediaIncludeSubfolders
            ? " Subfolders are scanned automatically."
            : " Only the selected folder is scanned.";
        StartDescription.Text = $"{action} {MediaLabel} into {folders}. Review every move before anything changes.{scope}";
        UpdateSummary();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        OperationUpdates.UndoCompleted -= OnBatchUndone;
        OperationUpdates.UndoCompleted += OnBatchUndone;
        ApplyMedia();
        try
        {
            _locations ??= await Features.GetLocationsAsync();
            LibraryLink.IsEnabled = LibraryMenuItem.IsEnabled = (IsVideos ? _locations.Videos : _locations.Pictures) is not null;
            DownloadsLink.IsEnabled = DownloadsMenuItem.IsEnabled = _locations.Downloads is not null;
            DesktopLink.IsEnabled = DesktopMenuItem.IsEnabled = _locations.Desktop is not null;
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't load folders", error.Message); }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Thumbnails and the date check keep going so the gallery is ready
        // when the page is shown again; only playback stops.
        OperationUpdates.UndoCompleted -= OnBatchUndone;
        SaveTileSize();
        StopMediaPlayback();
        _viewerCts?.Cancel();
    }

    // ---- Steps ---------------------------------------------------------------

    private void ShowStep(UIElement step)
    {
        if (step != PreviewPanel) CloseViewer();
        foreach (UIElement panel in new UIElement[] { StartPanel, PreviewPanel, DonePanel })
            panel.Visibility = panel == step ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnStartOverClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogOpen) return;
        ClearPreview();
        _source = null; _lastBatchId = null; _lastFolder = null; Status.IsOpen = false;
        ShowStep(StartPanel);
    }

    private async void OnBackToGalleryClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogOpen) return;
        if (_source is not null) await PreviewAsync();
        else ShowStep(StartPanel);
    }

    // ---- Choosing a folder ---------------------------------------------------

    private async void OnLibraryClick(object sender, RoutedEventArgs e) { if ((IsVideos ? _locations?.Videos : _locations?.Pictures) is { } path) await OpenFolderAsync(path); }
    private async void OnDownloadsClick(object sender, RoutedEventArgs e) { if (_locations?.Downloads is { } path) await OpenFolderAsync(path); }
    private async void OnDesktopClick(object sender, RoutedEventArgs e) { if (_locations?.Desktop is { } path) await OpenFolderAsync(path); }

    private async void OnChooseFolderClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _choosingFolder || _dialogOpen) return;
        _choosingFolder = true;
        try
        {
            var picker = new FolderPicker(); picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow!));
            if (await picker.PickSingleFolderAsync() is { } folder) await OpenFolderAsync(folder.Path);
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't open the folder picker", error.Message); }
        finally { _choosingFolder = false; }
    }

    private void OnFolderDragOver(object sender, DragEventArgs e)
    {
        if (_busy || _choosingFolder || _dialogOpen || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.Caption = $"Open {MediaLabel} in this folder";
    }

    private async void OnFolderDrop(object sender, DragEventArgs e)
    {
        if (_busy || _choosingFolder || _dialogOpen || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        _choosingFolder = true;
        string? path = null;
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            path = items.OfType<StorageFolder>().FirstOrDefault()?.Path;
            if (string.IsNullOrEmpty(path))
                Show(InfoBarSeverity.Informational, "Drop a folder", $"Choose a local folder containing {MediaLabel}.");
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't read the dropped folder", error.Message); }
        finally { _choosingFolder = false; deferral.Complete(); }
        if (!string.IsNullOrEmpty(path)) await OpenFolderAsync(path);
    }

    /// <summary>Inside the Organize tabs, whose header already names the section and this tab.</summary>
    internal void UseAsTab()
    {
        SectionText.Visibility = Visibility.Collapsed;
        TitleText.Visibility = Visibility.Collapsed;
        PageRoot.Padding = new Thickness(24, 4, 24, 24);
    }

    internal Task OpenFolderFromScanAsync(string path)
    {
        if (!_busy && !_choosingFolder && !_dialogOpen) return OpenFolderAsync(path);
        Show(InfoBarSeverity.Informational, "Media sorting is busy", "Finish the current operation before reviewing another folder.");
        return Task.CompletedTask;
    }

    private async Task OpenFolderAsync(string path)
    {
        if (_busy || _dialogOpen) return;
        _source = path;
        await PreviewAsync();
    }

    // ---- Scanning & Preview --------------------------------------------------

    private async Task PreviewAsync()
    {
        if (_busy || _source is null) return;
        ClearPreview();
        int generation = ++_previewGeneration;
        string sourcePath = _source;
        AppSettings settings = SettingsService.Current;
        _collisionHandling = settings.OrganizeCollisions;
        bool includeSubfolders = settings.MediaIncludeSubfolders;
        string mediaFilter = MediaFilter;

        // Switch to the gallery at once so the folder opens without waiting on
        // the date check. The quick listing fills it; dates follow in the background.
        FolderName.Text = DisplayFolderName(sourcePath);
        FolderPath.Text = sourcePath;
        LibraryCountText.Text = "";
        LibraryCountText.Visibility = Visibility.Collapsed;
        SkippedButton.Visibility = Visibility.Collapsed;
        TidyState.Visibility = Visibility.Collapsed;
        ShowStep(PreviewPanel);
        SetBusy(true);
        Status.IsOpen = false;
        CancellationTokenSource operation = _cancellation!;
        SetProgress($"Finding {MediaLabel}…");
        bool listed = false;
        try
        {
            _snapshot = await Task.Run(() =>
            {
                if (!Directory.Exists(sourcePath))
                    throw new DirectoryNotFoundException("This folder no longer exists or can't be opened.");
                return MediaLibraryScanner.Scan(sourcePath, mediaFilter, includeSubfolders, operation.Token);
            }, operation.Token);

            BuildGalleryItems(_snapshot);
            PopulateFilterControls();
            ApplyFilters();
            if (_snapshot.Truncated)
            {
                Show(InfoBarSeverity.Informational, $"Showing the first {MediaLibraryScanner.MaxItems:N0} {MediaLabel}",
                    "Choose a smaller folder to browse everything in it.");
            }
            listed = true;
        }
        catch (Exception error) when (error is OperationCanceledException || error is NativeCoreException { Code: "cancelled" })
        {
            ClearPreview();
            ShowStep(StartPanel);
            Show(InfoBarSeverity.Informational, "Scan cancelled", "No files were moved.");
        }
        catch (Exception error)
        {
            ClearPreview();
            Show(InfoBarSeverity.Error, "Couldn't open this folder", error.Message);
            ShowStep(StartPanel);
        }
        finally { SetBusy(false); }

        if (listed && generation == _previewGeneration)
            _planTask = PlanInBackgroundAsync(generation, sourcePath, mediaFilter, includeSubfolders, settings);
    }

    /// <summary>
    /// Reads capture dates and plans the moves while the gallery stays usable.
    /// Browsing and playback never wait on this; only moving files does.
    /// </summary>
    private async Task PlanInBackgroundAsync(int generation, string sourcePath, string mediaFilter, bool includeSubfolders, AppSettings settings)
    {
        var planning = new CancellationTokenSource();
        _planCts = planning;
        _planning = true;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Visible;
        SetProgress($"Reading dates for {Files(_allItems.Count)}…");
        UpdateSummary();
        bool current() => generation == _previewGeneration && !AppClosing.Started;
        try
        {
            OrganizePlan plan = await Features.PlanAsync(sourcePath, "date", DateFolders,
                string.IsNullOrWhiteSpace(_destination) ? null : _destination,
                skipCollisions: _collisionHandling == "skip", media: mediaFilter,
                cancellation: planning.Token,
                mediaOptions: new(includeSubfolders, settings.MediaScreenshotsFolder,
                    settings.MediaRenameByDate, settings.MediaFindDuplicates),
                progress: new Progress<OrganizePlanProgress>(update =>
                {
                    if (!current() || planning.IsCancellationRequested) return;
                    string step = update.Stage == "sampling" ? "Checking for duplicates" : "Verifying duplicate matches";
                    string detail = update.TotalBytes >= 64 * 1024 * 1024
                        ? $"{Ui.Size(update.ProcessedBytes)} of {Ui.Size(update.TotalBytes)}"
                        : $"{update.Completed:N0} of {update.Total:N0}";
                    SetProgress($"{step} · {detail}");
                }));
            if (!current()) return;

            _plan = plan;
            AttachPlan(plan);
            PopulateFilterControls();
            ApplyFilters();
            // Skipped entries mix files left alone with folders that were never
            // scanned (too deep, protected). Count them apart so the label is honest.
            int skippedFolders = plan.Skipped.Length == 0 ? 0
                : await Task.Run(() => plan.Skipped.Count(item => Directory.Exists(item.Path)));
            if (!current()) return;
            SkippedButton.Content = SkippedLabel(plan.Skipped.Length - skippedFolders, skippedFolders);
            SkippedButton.Visibility = plan.Skipped.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshViewerDetails();
        }
        catch (Exception error) when (error is OperationCanceledException || error is NativeCoreException { Code: "cancelled" })
        {
            if (!current()) return;
            MarkPlanUnavailable();
            Show(InfoBarSeverity.Informational, "Date check stopped",
                $"You can keep browsing. Open the folder again to sort {MediaLabel}.");
        }
        catch (Exception error)
        {
            if (!current()) return;
            MarkPlanUnavailable();
            Show(InfoBarSeverity.Warning, $"Sorting isn't available for this folder",
                $"{error.Message} You can still browse and play everything here.");
        }
        finally
        {
            if (current())
            {
                _planning = false;
                _planCts = null;
                if (!_busy)
                {
                    CancelButton.Visibility = Visibility.Collapsed;
                    SetProgress(null);
                }
                UpdateSummary();
            }
            planning.Dispose();
        }
    }

    /// <summary>Stops a running date check; its late result is ignored by generation.</summary>
    private void CancelPlanning()
    {
        _previewGeneration++;
        try { _planCts?.Cancel(); } catch (ObjectDisposedException) { }
        _planCts = null;
        if (!_planning) return;
        _planning = false;
        if (!_busy)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            SetProgress(null);
        }
    }

    private static string SkippedLabel(int files, int folders)
    {
        string fileText = files == 1 ? "1 file kept in place" : $"{files:N0} files kept in place";
        string folderText = folders == 1 ? "1 folder not scanned" : $"{folders:N0} folders not scanned";
        return files > 0 && folders > 0 ? $"{fileText} · {folderText}" : folders > 0 ? folderText : fileText;
    }

    private void MarkPlanUnavailable()
    {
        foreach (MediaGalleryItem item in _allItems)
            item.PlanState = MediaPlanState.Unavailable;
        RefreshViewerDetails();
    }

    private void BuildGalleryItems(MediaLibraryScanner.ScanSnapshot snapshot)
    {
        // The scanner already lists newest first, so this order stays put when dates arrive.
        var items = new List<MediaGalleryItem>(snapshot.Items.Length);
        foreach (MediaLibraryScanner.MediaFileEntry entry in snapshot.Items)
        {
            items.Add(new MediaGalleryItem
            {
                FullPath = entry.FullPath,
                FileName = entry.FileName,
                RelativeFolder = entry.RelativeFolder,
                Extension = entry.Extension,
                SizeBytes = entry.SizeBytes,
                ModifiedLocal = entry.ModifiedLocal,
                SortDate = entry.ModifiedLocal,
                IsVideo = entry.IsVideo,
            });
        }

        _allItems = items;
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();
    }

    private void AttachPlan(OrganizePlan plan)
    {
        var byId = plan.Operations.ToDictionary(file => file.Id);
        var planRowsByPath = new Dictionary<string, MediaReviewRow>(StringComparer.OrdinalIgnoreCase);
        foreach (PlannedOperation file in plan.Operations.Where(op => op.CompanionOf is null))
        {
            PlannedOperation[] companions = file.CompanionIds?.Select(id => byId[id]).ToArray() ?? [];
            string? keeper = file.DuplicateOf is uint id ? byId[id].FileName : null;
            planRowsByPath[file.Source] = new MediaReviewRow(file, companions, keeper);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaGalleryItem item in _allItems)
        {
            seen.Add(item.FullPath);
            planRowsByPath.TryGetValue(item.FullPath, out MediaReviewRow? row);
            item.PlanRow = row;
            item.IsSelectedForSort = row is not null;
            item.PlanState = MediaPlanState.Ready;
            item.SortDate = TakenDate(row) ?? item.ModifiedLocal;
        }

        // A file the planner found but the quick listing did not (a format it
        // doesn't list, or one added meanwhile) still has to be reviewable.
        foreach (MediaReviewRow row in planRowsByPath.Values)
        {
            if (!seen.Add(row.Primary.Source)) continue;
            string ext = Path.GetExtension(row.Primary.FileName).TrimStart('.');
            _allItems.Add(new MediaGalleryItem
            {
                FullPath = row.Primary.Source,
                FileName = row.Primary.FileName,
                RelativeFolder = row.Primary.RelativeFolder ?? "",
                Extension = ext.ToUpperInvariant(),
                SizeBytes = row.Primary.SizeBytes,
                ModifiedLocal = DateTime.TryParse(row.Primary.Modified, out DateTime parsed) ? parsed : DateTime.MinValue,
                SortDate = TakenDate(row) ?? (DateTime.TryParse(row.Primary.Modified, out DateTime modified) ? modified : DateTime.MinValue),
                IsVideo = MediaLibraryScanner.IsVideoExtension(ext),
                PlanRow = row,
                PlanState = MediaPlanState.Ready,
                IsSelectedForSort = true,
            });
        }
        // Order by date taken now that it is known. A stable order means the
        // gallery only rebinds when a photo actually moves to another place.
        _allItems.Sort(NewestFirst);
    }

    private static DateTime? TakenDate(MediaReviewRow? row) =>
        row?.Primary.Captured is { } captured
        && DateTime.TryParseExact(captured, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime taken)
            ? taken : null;

    private void RefreshViewerDetails()
    {
        if (_viewerIndex < 0 || _viewerIndex >= _filteredItems.Length || ViewerOverlay.Visibility != Visibility.Visible) return;
        MediaGalleryItem item = _filteredItems[_viewerIndex];
        ViewerMetaText.Text = $"{item.SizeText} · {item.DateLine}"
            + (string.IsNullOrEmpty(item.CompanionNote) ? "" : $" · {item.CompanionNote}")
            + (string.IsNullOrEmpty(item.KeeperNote) ? "" : $" · {item.KeeperNote}");
        ViewerRouteText.Text = item.PlanState switch
        {
            MediaPlanState.Pending => "Checking date…",
            MediaPlanState.Unavailable => "",
            _ => item.CanSort ? $"Destination: {item.PlanRow!.Primary.DestinationFolder}" : "Already organized",
        };
        ViewerSortCheck.Visibility = item.CanSort ? Visibility.Visible : Visibility.Collapsed;
        ViewerSortCheck.IsChecked = item.IsSelectedForSort;
    }

    private void PopulateFilterControls()
    {
        // Keep the folder and status the user picked when the plan arrives.
        string? keptFolder = (FolderFilterBox.SelectedItem as FolderFilterOption)?.RelativePath;
        string keptStatus = (StatusFilterBox.SelectedItem as StatusFilterOption)?.Key ?? "all";
        _updatingFilters = true;
        try
        {
            int folderCount = _allItems.Select(i => i.RelativeFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var folderOptions = new List<FolderFilterOption>
            {
                new(null, folderCount <= 1
                    ? $"All folders ({_allItems.Count:N0})"
                    : $"All {folderCount:N0} folders ({_allItems.Count:N0})"),
            };

            foreach (IGrouping<string, MediaGalleryItem> group in _allItems
                .GroupBy(i => i.RelativeFolder, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key.Length > 0 ? 1 : 0)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                string label = string.IsNullOrEmpty(group.Key)
                    ? $"Root folder ({group.Count():N0})"
                    : $"{group.Key} ({group.Count():N0})";
                folderOptions.Add(new FolderFilterOption(group.Key, label));
            }

            FolderFilterBox.ItemsSource = folderOptions;
            FolderFilterBox.SelectedIndex = Math.Max(0, folderOptions.FindIndex(option =>
                string.Equals(option.RelativePath, keptFolder, StringComparison.OrdinalIgnoreCase)));

            var statusOptions = new List<StatusFilterOption> { new("all", $"All media ({_allItems.Count:N0})") };
            if (_plan is not null)
            {
                int sortableCount = _allItems.Count(i => i.CanSort);
                int organizedCount = _allItems.Count - sortableCount;
                int dupCount = _allItems.Count(i => i.IsDuplicate);
                statusOptions.Add(new("sort", $"Ready to sort ({sortableCount:N0})"));
                if (organizedCount > 0)
                    statusOptions.Add(new("organized", $"Already organized ({organizedCount:N0})"));
                if (dupCount > 0)
                    statusOptions.Add(new("duplicates", $"Duplicates ({dupCount:N0})"));
            }

            StatusFilterBox.ItemsSource = statusOptions;
            StatusFilterBox.SelectedIndex = Math.Max(0, statusOptions.FindIndex(option => option.Key == keptStatus));

            string folderSummary = folderCount <= 1 ? "" : $" across {folderCount:N0} folders";
            LibraryCountText.Text = $"{_allItems.Count:N0} {MediaLabel}{folderSummary}"
                + (SettingsService.Current.MediaIncludeSubfolders ? " · subfolders included" : "");
            LibraryCountText.Visibility = Visibility.Visible;
        }
        finally { _updatingFilters = false; }
    }

    private void ApplyFilters()
    {
        string? folderKey = (FolderFilterBox.SelectedItem as FolderFilterOption)?.RelativePath;
        string statusKey = (StatusFilterBox.SelectedItem as StatusFilterOption)?.Key ?? "all";

        IEnumerable<MediaGalleryItem> query = _allItems;
        if (folderKey is not null)
            query = query.Where(item => string.Equals(item.RelativeFolder, folderKey, StringComparison.OrdinalIgnoreCase));

        query = statusKey switch
        {
            "sort" => query.Where(item => item.CanSort),
            "organized" => query.Where(item => !item.CanSort),
            "duplicates" => query.Where(item => item.IsDuplicate),
            _ => query,
        };

        // Month sections in date order. Rebinding resets scrolling, so the bound
        // view is kept when the plan only updated items already on screen.
        MediaGalleryItem[] next = query.ToArray();
        List<MediaMonthGroup> groups = GroupByMonth(next);
        string signature = string.Join('|', groups.Select(group => $"{group.Key}:{group.Count}"));
        if (_boundView is null || signature != _groupSignature || !next.SequenceEqual(_filteredItems))
        {
            _filteredItems = next;
            _groupSignature = signature;
            _boundView = new CollectionViewSource { IsSourceGrouped = true, Source = groups }.View;
        }

        bool empty = _filteredItems.Length == 0;
        ListViewBase active = ActiveGallery;
        foreach (ListViewBase view in new ListViewBase[] { CompactGrid, GalleryGrid, PreviewList })
        {
            bool shown = view == active && !empty;
            if (!shown) view.ItemsSource = null;
            else if (!ReferenceEquals(view.ItemsSource, _boundView)) view.ItemsSource = _boundView;
            view.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
        TidyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        if (empty)
        {
            bool hasAnyItems = _allItems.Count > 0;
            if (hasAnyItems)
            {
                TidyTitle.Text = $"No {MediaLabel} in this view";
                TidyDetail.Text = "Try switching the folder or status filter above.";
                EnableSubfoldersButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                int directSubfolders = _snapshot?.DirectSubfolderCount ?? 0;
                bool subfoldersOff = !SettingsService.Current.MediaIncludeSubfolders;
                TidyTitle.Text = $"No {MediaLabel} found here";
                TidyDetail.Text = subfoldersOff && directSubfolders > 0
                    ? $"This folder has {directSubfolders:N0} {(directSubfolders == 1 ? "subfolder" : "subfolders")} that weren't scanned. Turn on Subfolders to view and organize them."
                    : SettingsService.Current.MediaIncludeSubfolders
                        ? $"No {MediaLabel} were found in this folder or its subfolders."
                        : $"No {MediaLabel} were found directly in this folder.";
                EnableSubfoldersButton.Visibility = subfoldersOff && directSubfolders > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void ClearPreview()
    {
        CloseViewer();
        CancelPlanning();
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
        _plan = null;
        _snapshot = null;
        _allItems = [];
        _filteredItems = [];
        _boundView = null;
        _groupSignature = "";
        CompactGrid.ItemsSource = null;
        GalleryGrid.ItemsSource = null;
        PreviewList.ItemsSource = null;
        _updatingFilters = true;
        try
        {
            FolderFilterBox.ItemsSource = null;
            StatusFilterBox.ItemsSource = null;
        }
        finally { _updatingFilters = false; }
    }

    // ---- View Mode & Filters -------------------------------------------------

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingFilters) return;
        CloseViewer();
        ApplyFilters();
    }

    private const int MinTileSize = 64;
    private const int MaxTileSize = 240;

    private static string Layout => SettingsService.Current.MediaGalleryLayout is "compact" or "list"
        ? SettingsService.Current.MediaGalleryLayout : "cards";

    private ListViewBase ActiveGallery => Layout switch
    {
        "compact" => CompactGrid,
        "list" => PreviewList,
        _ => GalleryGrid,
    };

    private void ApplyLayoutButtons()
    {
        string layout = Layout;
        CompactViewButton.IsChecked = layout == "compact";
        CardsViewButton.IsChecked = layout == "cards";
        ListViewButton.IsChecked = layout == "list";
        TileSizeSlider.Visibility = layout == "compact" ? Visibility.Visible : Visibility.Collapsed;
        _updatingFilters = true;
        try { TileSizeSlider.Value = Math.Clamp(SettingsService.Current.MediaTileSize, MinTileSize, MaxTileSize); }
        finally { _updatingFilters = false; }
    }

    private void OnLayoutClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string layout }) return;
        if (layout != Layout) SettingsService.Remember(s => s.MediaGalleryLayout = layout);
        ApplyLayoutButtons();
        if (_allItems.Count > 0) ApplyFilters();
        if (layout == "compact") UpdateCompactTileSize();
    }

    private void OnTileSizeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingFilters) return;
        int size = (int)Math.Round(e.NewValue);
        if (size == SettingsService.Current.MediaTileSize) return;
        SettingsService.Current.MediaTileSize = size;
        _tileSizeDirty = true;
        _tileSizeSave.Start();
        UpdateCompactTileSize();
    }

    private bool _tileSizeDirty;

    private void OnCompactGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCompactTileSize();

    /// <summary>
    /// Fits whole columns to the width so squares run edge to edge, the way a phone
    /// gallery does. The chosen size is a target; the tile grows a little to fill the row.
    /// </summary>
    private void UpdateCompactTileSize()
    {
        if (CompactGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        double width = CompactGrid.ActualWidth - CompactGrid.Padding.Left - CompactGrid.Padding.Right - 12;
        if (width <= 0) return;
        int target = Math.Clamp(SettingsService.Current.MediaTileSize, MinTileSize, MaxTileSize);
        int columns = Math.Max(2, (int)Math.Floor(width / target));
        double size = Math.Floor(width / columns);
        if (Math.Abs(panel.ItemWidth - size) < 0.5) return;
        panel.ItemWidth = panel.ItemHeight = size;
    }

    private void OnGalleryWheel(object sender, PointerRoutedEventArgs e)
    {
        if (Layout != "compact" || !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control)) return;
        int delta = e.GetCurrentPoint(CompactGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        TileSizeSlider.Value = Math.Clamp(SettingsService.Current.MediaTileSize + (delta > 0 ? 16 : -16), MinTileSize, MaxTileSize);
        e.Handled = true;
    }

    private void SaveTileSize()
    {
        if (!_tileSizeDirty) return;
        _tileSizeDirty = false;
        int size = SettingsService.Current.MediaTileSize;
        SettingsService.Remember(s => s.MediaTileSize = size);
    }

    /// <summary>Newest first, by date taken when known, else last modified.</summary>
    private static int NewestFirst(MediaGalleryItem left, MediaGalleryItem right)
    {
        int byDate = right.SortDate.CompareTo(left.SortDate);
        return byDate != 0 ? byDate : StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
    }

    private static List<MediaMonthGroup> GroupByMonth(MediaGalleryItem[] items)
    {
        var groups = new List<MediaMonthGroup>();
        int start = 0;
        for (int index = 1; index <= items.Length; index++)
        {
            if (index < items.Length && SameMonth(items[index].SortDate, items[start].SortDate)) continue;
            DateTime month = items[start].SortDate;
            bool known = month > DateTime.MinValue;
            groups.Add(new MediaMonthGroup(
                known ? month.ToString("yyyy-MM", CultureInfo.InvariantCulture) : "unknown",
                known ? month.ToString("MMMM yyyy", CultureInfo.CurrentCulture) : "Unknown date",
                items[start..index]));
            start = index;
        }
        return groups;

        static bool SameMonth(DateTime a, DateTime b) => a.Year == b.Year && a.Month == b.Month;
    }

    private async void OnSubfoldersToggleClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogOpen)
        {
            SubfoldersCheck.IsChecked = SubfoldersMenuItem.IsChecked = SettingsService.Current.MediaIncludeSubfolders;
            return;
        }
        bool include = sender switch
        {
            ToggleMenuFlyoutItem item => item.IsChecked,
            CheckBox box => box.IsChecked == true,
            _ => !SettingsService.Current.MediaIncludeSubfolders,
        };
        SettingsService.Remember(s => s.MediaIncludeSubfolders = include);
        ApplyMedia();
        if (_source is not null && PreviewPanel.Visibility == Visibility.Visible)
            await PreviewAsync();
    }

    private async void OnEnableSubfoldersClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogOpen) return;
        SettingsService.Remember(s => s.MediaIncludeSubfolders = true);
        ApplyMedia();
        if (_source is not null) await PreviewAsync();
    }

    // ---- Lazy Thumbnails -----------------------------------------------------

    private void OnMediaContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (sender == CompactGrid) UpdateCompactTileSize();
        if (args.Item is not MediaGalleryItem item) return;
        if (args.InRecycleQueue)
        {
            item.IsPointerOver = false;
            // Scrolled away before its thumbnail loaded: drop it from the queue so
            // the tiles now on screen load first. It is requested again if shown.
            if (!item.HasThumbnail && item.ThumbnailLoad is { } pending)
            {
                pending.Cancel();
                item.ThumbnailLoad = null;
                item.ThumbnailRequested = false;
            }
            return;
        }
        if (item.ThumbnailRequested || item.HasThumbnail || _thumbnailCts is not { } gallery) return;
        item.ThumbnailRequested = true;
        var load = CancellationTokenSource.CreateLinkedTokenSource(gallery.Token);
        item.ThumbnailLoad = load;
        _ = LoadItemThumbnailAsync(item, load);
    }

    private static async Task LoadItemThumbnailAsync(MediaGalleryItem item, CancellationTokenSource load)
    {
        CancellationToken cancel = load.Token;
        try
        {
            ImageSource? image = await MediaThumbnailLoader.LoadThumbnailAsync(item.FullPath, item.IsVideo, cancel);
            if (image is not null && !cancel.IsCancellationRequested && !AppClosing.Started)
                item.Thumbnail = image;
            else if (cancel.IsCancellationRequested)
                item.ThumbnailRequested = false;
        }
        finally
        {
            if (ReferenceEquals(item.ThumbnailLoad, load)) item.ThumbnailLoad = null;
            load.Dispose();
        }
    }

    // ---- In-App Photo Viewer & Video Player ----------------------------------

    private void OnGalleryItemClick(object sender, ItemClickEventArgs e)
    {
        if (_busy || e.ClickedItem is not MediaGalleryItem item) return;
        int index = Array.IndexOf(_filteredItems, item);
        if (index >= 0) _ = OpenViewerAtAsync(index);
    }

    private async Task OpenViewerAtAsync(int index)
    {
        if (index < 0 || index >= _filteredItems.Length) return;
        _viewerIndex = index;
        MediaGalleryItem item = _filteredItems[index];

        _viewerCts?.Cancel();
        _viewerCts?.Dispose();
        _viewerCts = new CancellationTokenSource();
        CancellationToken cancel = _viewerCts.Token;

        StopMediaPlayback();
        ViewerPhotoImage.Source = null;
        PhotoScroll.Visibility = Visibility.Collapsed;
        VideoStage.Visibility = Visibility.Collapsed;
        VideoErrorCard.Visibility = Visibility.Collapsed;

        ViewerTitle.Text = item.FileName;
        ViewerPositionText.Text = $"{index + 1:N0} of {_filteredItems.Length:N0}";
        ViewerSubfolderText.Text = item.FolderDisplay;
        ViewerPrevButton.IsEnabled = index > 0;
        ViewerNextButton.IsEnabled = index < _filteredItems.Length - 1;
        ViewerOverlay.Visibility = Visibility.Visible;
        RefreshViewerDetails();

        if (item.IsVideo)
        {
            await StartVideoPlaybackAsync(item, cancel);
        }
        else
        {
            ViewerBusy.IsActive = true;
            try
            {
                ImageSource? full = await MediaThumbnailLoader.LoadFullPhotoAsync(item.FullPath, cancel);
                if (cancel.IsCancellationRequested || _viewerIndex != index) return;
                ViewerPhotoImage.Source = full ?? item.Thumbnail;
                PhotoScroll.ChangeView(null, null, 1f, disableAnimation: true);
                PhotoScroll.Visibility = Visibility.Visible;
            }
            finally
            {
                if (!cancel.IsCancellationRequested) ViewerBusy.IsActive = false;
            }
        }
    }

    private async Task StartVideoPlaybackAsync(MediaGalleryItem item, CancellationToken cancel)
    {
        ViewerBusy.IsActive = true;
        VideoStage.Visibility = Visibility.Visible;
        VideoErrorCard.Visibility = Visibility.Collapsed;
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(item.FullPath);
            if (cancel.IsCancellationRequested || AppClosing.Started) return;

            if (_mediaPlayer is null)
            {
                _mediaPlayer = new MediaPlayer { AutoPlay = true };
                _mediaPlayer.MediaFailed += OnMediaPlayerFailed;
                VideoPlayer.SetMediaPlayer(_mediaPlayer);
            }

            MediaSource source = MediaSource.CreateFromStorageFile(file);
            _activeMediaSource = source;
            _mediaPlayer.Source = source;
            _mediaPlayer.Play();
        }
        catch (Exception error)
        {
            if (!cancel.IsCancellationRequested)
            {
                VideoErrorText.Text = $"Windows couldn't open this video format in-app ({error.Message}). You can still open it in your default player.";
                VideoErrorCard.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!cancel.IsCancellationRequested) ViewerBusy.IsActive = false;
        }
    }

    private void OnMediaPlayerFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (AppClosing.Started || ViewerOverlay.Visibility != Visibility.Visible) return;
            string detail = string.IsNullOrWhiteSpace(args.ErrorMessage)
                ? "The codec for this video may not be installed in Windows Media Foundation."
                : args.ErrorMessage;
            VideoErrorText.Text = detail;
            VideoErrorCard.Visibility = Visibility.Visible;
        });
    }

    private void StopMediaPlayback()
    {
        try
        {
            if (_mediaPlayer is not null)
            {
                _mediaPlayer.Pause();
                _mediaPlayer.Source = null;
            }
        }
        catch (Exception) { }
        _activeMediaSource?.Dispose();
        _activeMediaSource = null;
    }

    private void CloseViewer()
    {
        _viewerCts?.Cancel();
        StopMediaPlayback();
        ViewerPhotoImage.Source = null;
        ViewerOverlay.Visibility = Visibility.Collapsed;
        _viewerIndex = -1;
    }

    private void OnCloseViewerClick(object sender, RoutedEventArgs e) => CloseViewer();
    private void OnViewerPrevClick(object sender, RoutedEventArgs e) { if (_viewerIndex > 0) _ = OpenViewerAtAsync(_viewerIndex - 1); }
    private void OnViewerNextClick(object sender, RoutedEventArgs e) { if (_viewerIndex >= 0 && _viewerIndex < _filteredItems.Length - 1) _ = OpenViewerAtAsync(_viewerIndex + 1); }

    private void OnViewerSortCheckClick(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _filteredItems.Length) return;
        MediaGalleryItem item = _filteredItems[_viewerIndex];
        if (!item.CanSort) return;
        item.IsSelectedForSort = ViewerSortCheck.IsChecked == true;
        UpdateSummary();
    }

    private void OnViewerOpenExplorerClick(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _filteredItems.Length) return;
        string path = _filteredItems[_viewerIndex].FullPath;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = true,
                Arguments = $"/select,\"{path}\"",
            };
            Process.Start(start)?.Dispose();
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't open Explorer", error.Message); }
    }

    private void OnViewerOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _filteredItems.Length) return;
        string path = _filteredItems[_viewerIndex].FullPath;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't open file", error.Message); }
    }

    private void OnViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible) return;
        if (e.Key == VirtualKey.Escape) { CloseViewer(); e.Handled = true; }
        else if (e.Key == VirtualKey.Left && _viewerIndex > 0) { _ = OpenViewerAtAsync(_viewerIndex - 1); e.Handled = true; }
        else if (e.Key == VirtualKey.Right && _viewerIndex < _filteredItems.Length - 1) { _ = OpenViewerAtAsync(_viewerIndex + 1); e.Handled = true; }
    }

    // ---- Selection & Summary -------------------------------------------------

    private void OnItemSortCheckClick(object sender, RoutedEventArgs e) => UpdateSummary();

    private void OnTilePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaGalleryItem item }) item.IsPointerOver = true;
    }

    private void OnTilePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaGalleryItem item }) item.IsPointerOver = false;
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (MediaGalleryItem item in _filteredItems)
            if (item.CanSort) item.IsSelectedForSort = true;
        UpdateSummary();
    }

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        foreach (MediaGalleryItem item in _filteredItems)
            if (item.CanSort) item.IsSelectedForSort = false;
        UpdateSummary();
    }

    private PlannedOperation[] SelectedFiles() =>
        _allItems.Where(item => item.CanSort && item.IsSelectedForSort)
            .SelectMany(item => item.PlanRow!.Files)
            .ToArray();

    internal async Task<OrganizePlan> PreviewFixtureAsync(string folder, int expectedRows)
    {
        await OpenFolderAsync(folder);
        if (_planTask is { } planning) await planning;
        UpdateLayout();
        int selectedRows = _allItems.Count(item => item.CanSort && item.IsSelectedForSort);
        if (_plan is not { } plan || PreviewPanel.Visibility != Visibility.Visible
            || !ApplyButton.IsEnabled || selectedRows != expectedRows
            || SelectedFiles().Length != plan.Operations.Length)
        {
            throw new InvalidOperationException($"The {MediaLabel} preview did not select the expected fixture moves. {Status.Message}");
        }
        return plan;
    }

    private void UpdateSummary()
    {
        PlannedOperation[] selected = SelectedFiles();
        int sortableRows = _allItems.Count(item => item.CanSort);
        int organizedRows = _allItems.Count - sortableRows;
        bool hasSortable = !_planning && _plan is not null && _plan.Operations.Length > 0;

        SelectionActions.Visibility = hasSortable ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.Visibility = hasSortable ? Visibility.Visible : Visibility.Collapsed;
        ApplyButton.IsEnabled = !_busy && !_dialogOpen && hasSortable && selected.Length > 0;
        ApplyButton.Content = selected.Length > 0 ? $"Move {Files(selected.Length)}" : "Move files";

        if (_planning)
        {
            SummaryText.Text = $"Showing {_allItems.Count:N0} {MediaLabel}. Reading dates to plan the sort; you can browse and play in the meantime.";
            return;
        }
        if (_plan is null)
        {
            SummaryText.Text = _allItems.Count > 0 && PreviewPanel.Visibility == Visibility.Visible
                ? $"Showing {_allItems.Count:N0} {MediaLabel}. Browse only."
                : "";
            return;
        }

        if (!hasSortable)
        {
            SummaryText.Text = organizedRows > 0
                ? $"All {organizedRows:N0} {MediaLabel} are already organized. Click any item to preview."
                : _plan.OtherFiles > 0 ? $"{_plan.OtherFiles:N0} non-media files left untouched" : "";
            return;
        }

        int folders = selected.Select(o => o.DestinationFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        string text = $"{selected.Length:N0} of {_plan.Operations.Length:N0} to move · {Ui.Size((ulong)selected.Sum(i => (decimal)i.SizeBytes))} into {folders:N0} {(folders == 1 ? "folder" : "folders")}";
        if (organizedRows > 0) text += $" · {organizedRows:N0} already organized";
        SummaryText.Text = text;
    }

    private async void OnSkippedClick(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _busy || _dialogOpen) return;
        var dialog = Dialog("Not included in this sort", null, null, "Close");
        dialog.Content = ReviewList(plan.Skipped.Select(i => $"{Path.GetRelativePath(plan.Source, i.Path)}\n{i.Reason}"));
        await ShowDialogAsync(dialog);
    }

    // ---- Moving --------------------------------------------------------------

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _busy || _planning || _dialogOpen) return;
        CloseViewer();
        PlannedOperation[] selected = SelectedFiles();

        PlannedOperation[] clashes = selected.Where(o => o.Renamed && o.CompanionOf is null).ToArray();
        string handling = _collisionHandling;
        if (clashes.Length > 0 && handling == "ask")
        {
            var ask = Dialog(
                "Some destinations already have a file with that name",
                "Keep both to use the names shown in the preview. Skipping a name clash leaves the whole group in place.",
                "Keep both", "Cancel", secondary: "Skip these files");
            ContentDialogResult answer = await ShowDialogAsync(ask);
            if (answer == ContentDialogResult.None) return;
            handling = answer == ContentDialogResult.Primary ? "keepBoth" : "skip";
        }
        if (handling == "skip") selected = selected.Where(o => !o.Renamed).ToArray();
        if (selected.Length == 0) return;

        var confirm = Dialog($"Move {Files(selected.Length)}?", null, "Move files", "Cancel");
        confirm.Content = ReviewList(selected.Select(o => $"{o.Source}\n\u2192 {o.Destination}"));
        confirm.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(confirm) != ContentDialogResult.Primary) return;

        SetBusy(true);
        SetProgress("Moving files…");
        try
        {
            string folderName = DisplayFolderName(plan.Source);
            OrganizeApplyResult result = await Features.ApplyAsync(plan, selected, $"Sorted {MediaLabel} in {folderName}", _cancellation!.Token);
            _lastBatchId = result.Moved > 0 ? result.BatchId : null;
            _lastFolder = result.Moved > 0 ? plan.Destination : plan.Source;
            int folders = selected.Select(o => o.DestinationFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            DoneIcon.Glyph = result.Failed > 0 ? "\uE7BA" : "\uE73E";
            bool stopped = _cancellation.IsCancellationRequested;
            DoneTitle.Text = stopped ? $"Stopped after moving {Files(result.Moved)}" : result.Moved == 0
                ? "No files moved" : result.Failed > 0
                ? $"Moved {result.Moved} of {Files(selected.Length)}"
                : $"Moved {Files(result.Moved)} into {folders} {(folders == 1 ? "folder" : "folders")}";
            DoneDetail.Text = result.Failed > 0
                ? string.Join("\n", result.Failures.Select(i => $"{i.FileName}: {i.Reason}"))
                : stopped ? "Completed moves are in History and can be undone where eligible. Remaining files were left in place." : "You can undo this now or later from History.";
            ClearPreview();
            UndoButton.Visibility = _lastBatchId is null ? Visibility.Collapsed : Visibility.Visible;
            ShowStep(DonePanel);
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't finish moving files", error.Message + " Check History before retrying; some moves may have completed."); }
        finally { SetBusy(false); }
    }

    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_lastBatchId is not { } batch || _busy || _dialogOpen) return;
        var confirm = Dialog("Undo these file moves?", "Only unchanged files with available original names can be restored. Conflicts will stay in place.", "Undo moves", "Cancel");
        confirm.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(confirm) != ContentDialogResult.Primary) return;
        SetBusy(true, canCancel: false);
        try
        {
            UndoResult result = await Features.UndoAsync(batch);
            OperationUpdates.PublishUndo(batch, result);
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't undo", error.Message); }
        finally { SetBusy(false); }
    }

    private void OnBatchUndone(string batch, UndoResult result)
    {
        if (_lastBatchId != batch) return;
        _lastBatchId = result.Conflicts.Length == 0 ? null : batch;
        _lastFolder = _source ?? _lastFolder;
        UndoButton.Visibility = _lastBatchId is null ? Visibility.Collapsed : Visibility.Visible;
        DoneIcon.Glyph = result.Conflicts.Length > 0 ? "\uE7BA" : "\uE7A7";
        DoneTitle.Text = $"Put back {Files(result.Restored)}";
        DoneDetail.Text = result.Conflicts.Length > 0
            ? string.Join("\n", result.Conflicts.Select(i => $"{i.FileName}: {i.Reason}"))
            : "All recorded moves in this batch have been restored.";
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e) => OpenDirectoryInExplorer(_lastFolder);
    private void OnOpenCurrentFolderClick(object sender, RoutedEventArgs e) => OpenDirectoryInExplorer(_plan?.Source ?? _source);

    private void OpenDirectoryInExplorer(string? folder)
    {
        if (_busy || string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            if (!Directory.Exists(folder))
            {
                Show(InfoBarSeverity.Informational, "Folder unavailable", folder);
                return;
            }
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = true };
            start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(folder));
            Process.Start(start)?.Dispose();
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't open the folder", error.Message); }
    }

    // ---- Options ---------------------------------------------------------------

    private async void OnOptionsClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _choosingFolder || _dialogOpen) return;
        var dates = new ComboBox { Header = "Date folders", ItemsSource = DateKindNames, SelectedIndex = Math.Max(0, Array.IndexOf(DateKinds, DateFolders)), HorizontalAlignment = HorizontalAlignment.Stretch };
        var names = new ComboBox { Header = "When a name is already taken", ItemsSource = new[] { "Ask me", "Keep both (rename the moved file)", "Skip the file" }, SelectedIndex = SettingsService.Current.OrganizeCollisions switch { "keepBoth" => 1, "skip" => 2, _ => 0 }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var destination = new TextBox { Header = "Put sorted folders in", PlaceholderText = "The same folder", Text = _destination };
        var mixed = new CheckBox { Content = IsVideos ? "Include photos" : "Include videos", IsChecked = MixMedia };
        var subfolders = new CheckBox { Content = "Include subfolders (up to 8 levels)", IsChecked = SettingsService.Current.MediaIncludeSubfolders };
        var screenshots = new CheckBox { Content = "Put screenshots in their own folder", IsChecked = SettingsService.Current.MediaScreenshotsFolder };
        var rename = new CheckBox { Content = "Rename to the date taken", IsChecked = SettingsService.Current.MediaRenameByDate };
        var duplicates = new CheckBox { Content = "Find exact duplicates", IsChecked = SettingsService.Current.MediaFindDuplicates };
        ToolTipService.SetToolTip(duplicates, "Reads file contents and can take longer for large video folders.");

        ContentDialog dialog = Dialog($"{(IsVideos ? "Videos" : "Photos")} options", null, "Apply", "Cancel");
        dialog.Content = new ScrollViewer
        {
            MaxHeight = 460,
            MinWidth = 360,
            Content = new StackPanel
            {
                Spacing = 10,
                Padding = new Thickness(0, 4, 8, 4),
                Children = { dates, mixed, subfolders, screenshots, rename, duplicates, destination, names },
            },
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        _destination = destination.Text.Trim();
        string collisions = names.SelectedIndex switch { 1 => "keepBoth", 2 => "skip", _ => "ask" };
        SettingsService.Remember(s =>
        {
            s.MediaDateFolders = DateKinds[Math.Max(0, dates.SelectedIndex)];
            if (IsVideos) s.VideosIncludePhotos = mixed.IsChecked == true;
            else s.PhotosIncludeVideos = mixed.IsChecked == true;
            s.MediaScreenshotsFolder = screenshots.IsChecked == true;
            s.MediaRenameByDate = rename.IsChecked == true;
            s.MediaFindDuplicates = duplicates.IsChecked == true;
            s.MediaIncludeSubfolders = subfolders.IsChecked == true;
            s.OrganizeCollisions = collisions;
        });
        ApplyMedia();
        if (_source is not null && PreviewPanel.Visibility == Visibility.Visible) await PreviewAsync();
    }

    // ---- Helpers ---------------------------------------------------------------

    private static string DisplayFolderName(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private ListView ReviewList(IEnumerable<string> items) => new()
    {
        ItemsSource = items.ToArray(),
        ItemTemplate = (DataTemplate)Resources["ReviewPathTemplate"],
        MaxHeight = 360,
        SelectionMode = ListViewSelectionMode.None,
    };

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen || XamlRoot is null) return ContentDialogResult.None;
        _dialogOpen = true;
        try { return await dialog.ShowAsync(); }
        catch (Exception error)
        {
            Show(InfoBarSeverity.Error, "Couldn't open the dialog", error.Message);
            return ContentDialogResult.None;
        }
        finally { _dialogOpen = false; }
    }

    private void SetProgress(string? text)
    {
        ProgressText.Text = text ?? "";
        ProgressText.Visibility = Ui.HasText(text);
        WorkRing.IsActive = !string.IsNullOrEmpty(text);
    }

    private ContentDialog Dialog(string title, string? message, string? primary, string close, string? secondary = null) => new()
    {
        Title = title,
        XamlRoot = XamlRoot,
        RequestedTheme = ActualTheme,
        PrimaryButtonText = primary ?? "",
        SecondaryButtonText = secondary ?? "",
        CloseButtonText = close,
        DefaultButton = primary is null ? ContentDialogButton.Close : ContentDialogButton.Primary,
        Content = message is null ? null : new ScrollViewer { MaxHeight = 360, Content = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Text = message } },
    };

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        Status.Severity = severity; Status.Title = title; Status.Message = message; Status.IsOpen = true;
    }

    private void SetBusy(bool busy, bool canCancel = true)
    {
        _busy = busy;
        if (busy) { _cancellation = new CancellationTokenSource(); CancelButton.IsEnabled = true; }
        else { _cancellation?.Dispose(); _cancellation = null; SetProgress(null); }
        CancelButton.Visibility = (busy && canCancel) || _planning ? Visibility.Visible : Visibility.Collapsed;
        StartBusy.IsActive = busy && StartPanel.Visibility == Visibility.Visible;
        PreviewBusy.IsActive = busy && PreviewPanel.Visibility == Visibility.Visible;
        DropZone.Opacity = StartBusy.IsActive ? 0.4 : 1;
        DropZone.IsHitTestVisible = SubfoldersCheck.IsEnabled = FolderButton.IsEnabled = StartOptionsLink.IsEnabled = OptionsButton.IsEnabled =
            CompactGrid.IsEnabled = GalleryGrid.IsEnabled = PreviewList.IsEnabled = UndoButton.IsEnabled = OpenFolderButton.IsEnabled = !busy;
        UpdateSummary();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_busy) _cancellation?.Cancel();
        else if (_planning) _planCts?.Cancel();
        SetProgress("Stopping…");
        CancelButton.IsEnabled = false;
    }
}
