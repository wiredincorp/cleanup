using System.Diagnostics;
using Cleanup.Interop;
using Cleanup.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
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
        _ => $"No date taken. Last changed {Primary.Modified}",
    };
    public string CompanionNote => Files.Length == 1 ? "" :
        $"+ {string.Join(", ", Files.Skip(1).Select(file => file.FileName))}";
    public string KeeperNote => keeper is null ? "" : $"Matches {keeper}";
    public string DestinationName => Path.GetFileName(Primary.Destination);
    public string RenameNote => Primary.FileName == DestinationName ? "" : $"Save as {DestinationName}";
    public string Size => Ui.Size((ulong)Files.Sum(file => (decimal)file.SizeBytes));
    public override string ToString() => $"{Primary.FileName}, {Primary.DestinationFolder} {CompanionNote} {KeeperNote}".TrimEnd();
}

public sealed record MediaReviewGroup(string Title, MediaReviewRow[] Items);

/// <summary>
/// Photos and Videos: choose a folder → review the moves → done. Only that kind
/// of file moves, into date folders built from when it was taken or recorded,
/// or when it last changed if the file doesn't say. Planning, moving, and undo
/// are the organizer's, so the same previews, History entries, and checks apply.
/// </summary>
public sealed partial class MediaSortView : UserControl
{
    private static readonly string[] DateKinds = ["yearMonth", "year", "month", "yearMonthDay"];
    private static readonly string[] DateKindNames = ["Year / Month", "Year", "Month", "Year / Month / Day"];

    private string _media = "photos";
    private OrganizePlan? _plan;
    private KnownLocations? _locations;
    private string? _source;
    private string? _lastBatchId;
    private string? _lastFolder;
    private bool _busy;
    private bool _choosingFolder;
    private bool _dialogOpen;
    private bool _settingPreview;
    private CollectionViewSource? _reviewGroups;
    private CancellationTokenSource? _cancellation;
    private string _collisionHandling = "ask";

    // Options (date folders and name handling are remembered; name handling is shared with Organize).
    private static string DateFolders => DateKinds.Contains(SettingsService.Current.MediaDateFolders)
        ? SettingsService.Current.MediaDateFolders : "yearMonth";
    private bool MixMedia => IsVideos ? SettingsService.Current.VideosIncludePhotos : SettingsService.Current.PhotosIncludeVideos;
    private string MediaFilter => MixMedia ? "photosAndVideos" : _media;
    private string _destination = "";

    public MediaSortView()
    {
        InitializeComponent();
        foreach (UIElement step in new UIElement[] { StartPanel, PreviewPanel, DonePanel }) Motion.ShowHide(step, rise: 14);
        ApplyMedia();
        Loaded += OnLoaded;
        Unloaded += (_, _) => OperationUpdates.UndoCompleted -= OnBatchUndone;
    }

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
        StartIcon.Glyph = PreviewIcon.Glyph = IsVideos ? "" : "";
        LibraryLink.Content = IsVideos ? "Videos" : "Pictures";
        string folders = DateFolders switch
        {
            "year" => "year folders",
            "month" => "month folders",
            "yearMonthDay" => "year, month and day folders",
            _ => "year and month folders",
        };
        string scope = SettingsService.Current.MediaIncludeSubfolders ? " Subfolders are included." : "";
        StartDescription.Text = $"Sort {MediaLabel} into {folders}. You'll review every move first.{scope}";
        UpdateSummary();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // The event is static, so a view that stayed subscribed after it left would never be released.
        OperationUpdates.UndoCompleted -= OnBatchUndone;
        OperationUpdates.UndoCompleted += OnBatchUndone;
        ApplyMedia();
        try
        {
            _locations ??= await Features.GetLocationsAsync();
            LibraryLink.IsEnabled = (IsVideos ? _locations.Videos : _locations.Pictures) is not null;
            DownloadsLink.IsEnabled = _locations.Downloads is not null;
            DesktopLink.IsEnabled = _locations.Desktop is not null;
        }
        catch (Exception error) { Show(InfoBarSeverity.Error, "Couldn't load folders", error.Message); }
    }

    // ---- Steps ---------------------------------------------------------------

    private void ShowStep(UIElement step)
    {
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
        e.DragUIOverride.Caption = $"Sort the {MediaLabel} in this folder";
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

    // ---- Preview -------------------------------------------------------------

    private async Task PreviewAsync()
    {
        if (_busy || _source is null) return;
        ClearPreview();
        SetBusy(true);
        Status.IsOpen = false;
        CancellationTokenSource operation = _cancellation!;
        SetProgress("Scanning folders…");
        try
        {
            AppSettings settings = SettingsService.Current;
            _collisionHandling = settings.OrganizeCollisions;
            _plan = await Features.PlanAsync(_source, "date", DateFolders,
                string.IsNullOrWhiteSpace(_destination) ? null : _destination,
                skipCollisions: _collisionHandling == "skip", media: MediaFilter,
                cancellation: operation.Token,
                mediaOptions: new(settings.MediaIncludeSubfolders, settings.MediaScreenshotsFolder,
                    settings.MediaRenameByDate, settings.MediaFindDuplicates),
                progress: new Progress<OrganizePlanProgress>(update =>
                {
                    if (_cancellation == operation && !operation.IsCancellationRequested)
                    {
                        string step = update.Stage == "sampling" ? "Checking for duplicates" : "Verifying duplicate matches";
                        string detail = update.TotalBytes >= 64 * 1024 * 1024
                            ? $"{Ui.Size(update.ProcessedBytes)} of {Ui.Size(update.TotalBytes)}"
                            : $"{update.Completed:N0} of {update.Total:N0}";
                        SetProgress($"{step} · {detail}");
                    }
                }));
            FolderName.Text = DisplayFolderName(_plan.Source);
            FolderPath.Text = _plan.Source;
            SetReviewRows(_plan);
            bool none = _plan.Operations.Length == 0;
            TidyState.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
            PreviewList.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
            string kind = MediaLabel;
            TidyTitle.Text = $"No {kind} to sort here";
            bool skipped = _plan.Skipped.Length > 0;
            TidyDetail.Text = skipped
                ? $"{(_plan.Skipped.Length == 1 ? "This file is" : $"These {_plan.Skipped.Length} files are")} staying where {(_plan.Skipped.Length == 1 ? "it is" : "they are")}:"
                : _plan.IncludeSubfolders ? $"There are no {kind} to move in the scanned folders."
                : $"There are no {kind} directly in this folder. Use Options to include subfolders.";
            // With nothing to move, the reasons are listed in the card itself instead of behind a link.
            string source = _plan.Source;
            SkippedList.ItemsSource = none && skipped
                ? _plan.Skipped.Select(i => new SkippedSummary(i.FileName, SkippedFolder(source, i.Path), i.Reason)).ToArray()
                : null;
            SkippedList.Visibility = none && skipped ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRowSpan(TidyHeader, none && skipped ? 1 : 2);
            TidyHeader.VerticalAlignment = none && skipped ? VerticalAlignment.Top : VerticalAlignment.Center;
            ApplyButton.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
            SkippedButton.Content = $"{_plan.Skipped.Length} staying in place";
            SkippedButton.Visibility = skipped && !none ? Visibility.Visible : Visibility.Collapsed;
            ShowStep(PreviewPanel);
            UpdateSummary();
        }
        catch (Exception error) when (error is OperationCanceledException || error is NativeCoreException { Code: "cancelled" })
        {
            ClearPreview();
            ShowStep(StartPanel);
            Show(InfoBarSeverity.Informational, "Preview cancelled", "No files were moved.");
        }
        catch (Exception error)
        {
            ClearPreview();
            Show(InfoBarSeverity.Error, "Couldn't open this folder", error.Message);
            ShowStep(StartPanel);
        }
        finally { SetBusy(false); }
    }

    private void SetReviewRows(OrganizePlan plan)
    {
        var byId = plan.Operations.ToDictionary(file => file.Id);
        MediaReviewRow[] rows = plan.Operations.Where(file => file.CompanionOf is null).Select(file =>
        {
            PlannedOperation[] companions = file.CompanionIds?.Select(id => byId[id]).ToArray() ?? [];
            string? keeper = file.DuplicateOf is uint id ? byId[id].FileName : null;
            return new MediaReviewRow(file, companions, keeper);
        }).ToArray();

        _settingPreview = true;
        try
        {
            if (plan.DuplicateCount == 0)
            {
                PreviewList.ItemsSource = rows;
            }
            else
            {
                var groups = new List<MediaReviewGroup>();
                MediaReviewRow[] normal = rows.Where(row => row.Primary.Kind != "duplicate").ToArray();
                if (normal.Length > 0) groups.Add(new("Date folders", normal));
                groups.Add(new($"Duplicates · {plan.DuplicateCount:N0} · {Ui.Size(plan.DuplicateBytes)}",
                    rows.Where(row => row.Primary.Kind == "duplicate").ToArray()));
                _reviewGroups = new CollectionViewSource
                {
                    IsSourceGrouped = true,
                    ItemsPath = new PropertyPath(nameof(MediaReviewGroup.Items)),
                    Source = groups,
                };
                PreviewList.ItemsSource = _reviewGroups.View;
            }
            PreviewList.SelectAll();
        }
        finally { _settingPreview = false; }
    }

    private void ClearPreview()
    {
        _plan = null;
        _settingPreview = true;
        PreviewList.ItemsSource = null;
        SkippedList.ItemsSource = null;
        _reviewGroups = null;
        _settingPreview = false;
    }

    private void OnPreviewSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingPreview) UpdateSummary();
    }

    private PlannedOperation[] SelectedFiles() =>
        PreviewList.SelectedItems.Cast<MediaReviewRow>().SelectMany(row => row.Files).ToArray();

    internal async Task<OrganizePlan> PreviewFixtureAsync(string folder, int expectedRows)
    {
        await OpenFolderAsync(folder);
        UpdateLayout();
        if (_plan is not { } plan || PreviewPanel.Visibility != Visibility.Visible
            || !ApplyButton.IsEnabled || PreviewList.SelectedItems.Count != expectedRows
            || SelectedFiles().Length != plan.Operations.Length)
        {
            throw new InvalidOperationException($"The {MediaLabel} preview did not select the expected fixture moves. {Status.Message}");
        }
        return plan;
    }

    private void UpdateSummary()
    {
        PlannedOperation[] selected = SelectedFiles();
        ApplyButton.IsEnabled = !_busy && !_dialogOpen && _plan is not null && selected.Length > 0;
        ApplyButton.Content = selected.Length > 0 ? $"Move {Files(selected.Length)}" : "Move files";
        if (_plan is null) { SummaryText.Text = ""; return; }
        string others = _plan.OtherFiles == 0 ? "" : _plan.OtherFiles == 1
            ? "1 other file stays in place" : $"{_plan.OtherFiles:N0} other files stay in place";
        if (_plan.Operations.Length == 0) { SummaryText.Text = others; return; }
        int folders = selected.Select(o => o.DestinationFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        SummaryText.Text = $"{selected.Length:N0} of {_plan.Operations.Length:N0} selected · {Ui.Size((ulong)selected.Sum(i => (decimal)i.SizeBytes))} into {folders:N0} {(folders == 1 ? "folder" : "folders")}"
            + (others.Length > 0 ? $" · {others}" : "");
    }

    private async void OnSkippedClick(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _busy || _dialogOpen) return;
        var dialog = Dialog("Staying in place", null, null, "Close");
        dialog.Content = ReviewList(plan.Skipped.Select(i => $"{Path.GetRelativePath(plan.Source, i.Path)}\n{i.Reason}"));
        await ShowDialogAsync(dialog);
    }

    // ---- Moving --------------------------------------------------------------

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _busy || _dialogOpen) return;
        PlannedOperation[] selected = SelectedFiles();

        // Only ask about name clashes when there are some.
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
        confirm.Content = ReviewList(selected.Select(o => $"{o.Source}\n→ {o.Destination}"));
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
            // Count date folders the way the preview summary does.
            int folders = selected.Select(o => o.DestinationFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            DoneIcon.Glyph = result.Failed > 0 ? "" : "";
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
        DoneIcon.Glyph = result.Conflicts.Length > 0 ? "" : "";
        DoneTitle.Text = $"Put back {Files(result.Restored)}";
        DoneDetail.Text = result.Conflicts.Length > 0
            ? string.Join("\n", result.Conflicts.Select(i => $"{i.FileName}: {i.Reason}"))
            : "All recorded moves in this batch have been restored.";
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _lastFolder is not { } folder) return;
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
        var dates = new ComboBox { Header = "Folders", ItemsSource = DateKindNames, SelectedIndex = Math.Max(0, Array.IndexOf(DateKinds, DateFolders)), HorizontalAlignment = HorizontalAlignment.Stretch };
        var names = new ComboBox { Header = "When a name is already taken", ItemsSource = new[] { "Ask me", "Keep both (rename the moved file)", "Skip the file" }, SelectedIndex = SettingsService.Current.OrganizeCollisions switch { "keepBoth" => 1, "skip" => 2, _ => 0 }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var destination = new TextBox { Header = "Put the folders in", PlaceholderText = "The same folder", Text = _destination };
        var mixed = new CheckBox { Content = IsVideos ? "Include photos" : "Include videos", IsChecked = MixMedia };
        var subfolders = new CheckBox { Content = "Include subfolders", IsChecked = SettingsService.Current.MediaIncludeSubfolders };
        var screenshots = new CheckBox { Content = "Put screenshots in their own folder", IsChecked = SettingsService.Current.MediaScreenshotsFolder };
        var rename = new CheckBox { Content = "Rename to the date taken", IsChecked = SettingsService.Current.MediaRenameByDate };
        var duplicates = new CheckBox { Content = "Find exact duplicates", IsChecked = SettingsService.Current.MediaFindDuplicates };
        ToolTipService.SetToolTip(duplicates, "Reads file contents and can take longer for large video folders.");
        ContentDialog dialog = Dialog("Options", null, "Done", "Cancel");
        dialog.Content = new ScrollViewer
        {
            MaxHeight = 440,
            Content = new StackPanel { Spacing = 8, Children = { dates, mixed, subfolders, screenshots, rename, duplicates, destination, names } },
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

    /// <summary>The folder a skipped file sits in, relative to the sorted folder; empty when it is directly inside.</summary>
    private static string SkippedFolder(string source, string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string? folder = Path.GetDirectoryName(Path.GetRelativePath(source, path));
        return string.IsNullOrEmpty(folder) || folder == "." ? "" : folder;
    }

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
        CancelButton.Visibility = busy && canCancel ? Visibility.Visible : Visibility.Collapsed;
        StartBusy.IsActive = busy && StartPanel.Visibility == Visibility.Visible;
        PreviewBusy.IsActive = busy && PreviewPanel.Visibility == Visibility.Visible;
        DropZone.Opacity = StartBusy.IsActive ? 0.4 : 1;
        DropZone.IsHitTestVisible = OptionsButton.IsEnabled = PreviewList.IsEnabled = UndoButton.IsEnabled = OpenFolderButton.IsEnabled = !busy;
        UpdateSummary();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _cancellation?.Cancel();
        SetProgress("Stopping…");
        CancelButton.IsEnabled = false;
    }
}
