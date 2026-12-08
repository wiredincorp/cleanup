using System.Numerics;
using Cleanup.Controls;
using Cleanup.Services;
using Cleanup.Views;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Cleanup;

public sealed partial class MainWindow : Window
{
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private BackdropKind? _appliedBackdrop;
    private bool _appliedTint;
    private AppSelectionPanel? _selectionPanel;

    // The page fading out for the navigation in progress, and a counter so that the newest request wins.
    private UIElement? _leaving;
    private int _navigation;
    private bool _selectingPreview;
    private bool _sidebarCollapsed;
    private UpdateCheck.Release? _update;

    private const double ExpandedSidebarWidth = 260;
    // 4 px pane padding each side around a 40 px item, so the 24 px icon column sits centered.
    private const double CollapsedSidebarWidth = 48;

    public MainWindow()
    {
        InitializeComponent();
        PerformanceAudit.Mark("windowXaml");
        if (AppEnvironment.IsTestCopy) TitleText.Text = "cleanup (test copy)";
        if (App.IsAdministrator)
        {
            AdminButton.Visibility = Visibility.Collapsed;
        }
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Cleanup.ico"));
        AppWindow.Resize(new SizeInt32(1240, 800));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 900;
            presenter.PreferredMinimumHeight = 580;
        }
        CenterOnScreen();

        PerformanceAudit.Mark("windowFrame");
        ApplyAppearance();
        PerformanceAudit.Mark("appearance");
        RootGrid.Loaded += (_, _) =>
        {
            UpdateCaptionInset();
            RootGrid.XamlRoot.Changed += (_, _) => UpdateCaptionInset();
            PerformanceAudit.WindowLoaded();
        };
        AppWindow.Changed += (_, _) => UpdateCaptionInset();
        SettingsService.Changed += ApplyAppearance;
        AccentService.WatchSystemChanges(DispatcherQueue, ApplyAppearance);
        Closed += (_, _) =>
        {
            AppClosing.Begin();
            SettingsService.Changed -= ApplyAppearance;
            UpdateCheck.Found -= ShowUpdate;
            if (ContentFrame.Content is SettingsPage settings) settings.FlushTint();
        };

        var toggleSidebar = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.B, Modifiers = Windows.System.VirtualKeyModifiers.Control };
        toggleSidebar.Invoked += (_, args) =>
        {
            args.Handled = true;
            if (PaneToggleButton.Visibility == Visibility.Visible) SetSidebarCollapsed(!_sidebarCollapsed, animate: true);
        };
        PaneToggleButton.KeyboardAccelerators.Add(toggleSidebar);
        PaneToggleButton.KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;
        SetSidebarCollapsed(SettingsService.Current.SidebarCollapsed, animate: false);
        UpdateCheck.Found += ShowUpdate;

        Nav.SelectedIndex = 0;
    }

    private void OnPaneToggleClick(object sender, RoutedEventArgs e) => SetSidebarCollapsed(!_sidebarCollapsed, animate: true);

    /// <summary>
    /// Shows the sidebar as icons only, or with labels. The column changes width once; the content then glides
    /// over on the compositor, so the motion keeps the display's refresh rate even on heavy pages.
    /// </summary>
    private void SetSidebarCollapsed(bool collapsed, bool animate)
    {
        bool changed = _sidebarCollapsed != collapsed;
        _sidebarCollapsed = collapsed;
        double before = SidebarColumn.Width.Value;
        double after = collapsed ? CollapsedSidebarWidth : ExpandedSidebarWidth;
        SidebarColumn.Width = new GridLength(after);
        string action = collapsed ? "Expand sidebar" : "Collapse sidebar";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PaneToggleButton, action);
        ToolTipService.SetToolTip(PaneToggleButton, action + " (Ctrl+B)");

        foreach (FrameworkElement item in Nav.Items.OfType<FrameworkElement>().Concat(SettingsNav.Items.OfType<FrameworkElement>()).Append(PatchNotesButton))
        {
            // Labels are the last column of each item's grid; with them hidden, the name shows as a tooltip.
            if ((item is ContentControl { Content: Grid row } ? row : null) is { } grid)
                foreach (TextBlock label in grid.Children.OfType<TextBlock>())
                {
                    label.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                    if (!collapsed && animate && changed) Motion.Enter(label, rise: 0);
                }
            ToolTipService.SetToolTip(item, collapsed ? Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(item) : null);
        }
        // The rail keeps the logo; the name returns with the other labels.
        TitleText.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (!collapsed && animate && changed) Motion.Enter(TitleText, rise: 0);
        PlaceSelectionPanel();

        if (changed)
        {
            SettingsService.Remember(settings => settings.SidebarCollapsed = collapsed);
            if (animate) Motion.Glide(ContentFrame, (float)(before - after), clipLeft: true);
        }
    }

    /// <summary>The Applications selection lives in the sidebar, or floats over the content while the sidebar is collapsed.</summary>
    private void PlaceSelectionPanel()
    {
        if (_selectionPanel is not { } panel) return;
        Panel? host = panel.Parent as Panel;
        if (_sidebarCollapsed)
        {
            if (!ReferenceEquals(FloatingSelection.Child, panel))
            {
                host?.Children.Remove(panel);
                panel.MaxHeight = Math.Max(0, RootGrid.ActualHeight - 160);
                FloatingSelection.Child = panel;
            }
        }
        else if (!ReferenceEquals(host, SelectionSlot))
        {
            FloatingSelection.Child = null;
            panel.MaxHeight = SelectionSlot.ActualHeight;
            SelectionSlot.Children.Add(panel);
        }
        UpdateFloatingSelection();
    }

    private void UpdateFloatingSelection() =>
        FloatingSelection.Visibility = _sidebarCollapsed && FloatingSelection.Child is UIElement { Visibility: Visibility.Visible } && Sidebar.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Shows the Update button for a newer release found at launch or from Settings.</summary>
    private void ShowUpdate(UpdateCheck.Release release)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ShowUpdate(release));
            return;
        }
        if (AppClosing.Started) return;
        bool first = _update is null;
        _update = release;
        UpdateText.Text = "Update";
        string text = $"Cleanup {release.Version} is available";
        ToolTipService.SetToolTip(UpdateButton, text + ". Open the release page.");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UpdateButton, text);
        if (ContentFrame.CurrentSourcePageType != typeof(CreditsPage)) UpdateButton.Visibility = Visibility.Visible;
        if (first) Motion.PopIn(UpdateButton, TimeSpan.Zero);
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_update is { } release) await Windows.System.Launcher.LaunchUriAsync(release.Page);
    }

    /// <summary>Checks once, a few seconds after launch, so the network never competes with the first page.</summary>
    internal async void CheckForUpdatesInBackground()
    {
        if (AppEnvironment.IsPackaged || AppEnvironment.IsTestCopy || !SettingsService.Current.CheckForUpdatesAutomatically || ReleaseLinks.Repository is not { } repository) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), AppClosing.Token);
            ReleaseVersion current = ReleaseVersion.FromAssembly(typeof(App).Assembly);
            if (await Task.Run(() => UpdateCheck.FindNewerAsync(repository, current, AppClosing.Token)) is { } release) UpdateCheck.Announce(release);
        }
        catch (Exception) { /* Offline or rate limited: Settings can still check by hand. */ }
    }

    private bool PrefersDark() => SettingsService.Current.Theme switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => _uiSettings.GetColorValue(UIColorType.Background).R < 128,
    };

    private void ApplyAppearance()
    {
        AppSettings settings = SettingsService.Current;
        bool dark = PrefersDark();
        RootGrid.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;

        BackdropKind backdrop = _accessibility.HighContrast ? BackdropKind.Solid : settings.Backdrop;
        bool tint = backdrop == BackdropKind.Acrylic && settings.AcrylicTintPreset != "system" &&
            Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported();
        if (_appliedBackdrop != backdrop || _appliedTint != tint)
        {
            if (tint)
            {
                var material = new TintedAcrylicBackdrop();
                material.Update(settings, dark);
                SystemBackdrop = material;
            }
            else SystemBackdrop = WindowMaterials.Create(backdrop);
            _appliedBackdrop = backdrop;
            _appliedTint = tint;
        }
        if (SystemBackdrop is TintedAcrylicBackdrop acrylic) acrylic.Update(settings, dark);
        if (SystemBackdrop is DwmAcrylicBackdrop system) system.SetDark(dark);
        SolidBackground.Background = new SolidColorBrush(_accessibility.HighContrast ? _uiSettings.GetColorValue(UIColorType.Background) : dark ? WindowMaterials.DarkSurface : WindowMaterials.LightSurface);
        SolidBackground.Visibility = SystemBackdrop is null ? Visibility.Visible : Visibility.Collapsed;

        // Caption buttons sit on the same surface as the rest of the window.
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        Color foreground = _accessibility.HighContrast ? _uiSettings.GetColorValue(UIColorType.Foreground) : dark ? Colors.White : Colors.Black;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x80, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x18, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x10, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonPressedForegroundColor = foreground;

        AccentService.Apply(RootGrid);
    }

    private async void OnRunAsAdminClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Run as administrator",
            Content = new StackPanel
            {
                Spacing = 12,
                MaxWidth = 440,
                Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = "Running as administrator lets cleanup read more of this PC.\n\n"
                            + "More install folders can be measured, including many Store apps, so more sizes show up.\n\n"
                            + "Windows’ activity log can be read, so last-run dates include programs a normal account cannot see.\n\n"
                            + "Uninstallers cleanup starts also run as administrator, so removals that need approval do not ask again.",
                    },
                    new CheckBox
                    {
                        Content = "Always run this app as administrator",
                        IsChecked = SettingsService.Current.RunAsAdministrator,
                    },
                },
            },
            PrimaryButtonText = "Restart as administrator",
            CloseButtonText = "Not now",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.ActualTheme,
        };
        if (dialog.Content is StackPanel panel && panel.Children.OfType<CheckBox>().FirstOrDefault() is CheckBox always)
        {
            always.Checked += (_, _) => SettingsService.Remember(settings => settings.RunAsAdministrator = true);
            always.Unchecked += (_, _) => SettingsService.Remember(settings => settings.RunAsAdministrator = false);
        }
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }
        App.RestartElevated();
    }
    internal void PreviewMaterial()
    {
        if (SystemBackdrop is TintedAcrylicBackdrop acrylic) acrylic.Update(SettingsService.Current, PrefersDark());
    }
    // Three 46 px caption buttons. RightInset can read 0 before Windows has laid the
    // buttons out, which put the title actions underneath minimize, maximize and close.
    private const double CaptionButtonsWidth = 3 * 46;

    private void UpdateCaptionInset()
    {
        double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
        double inset = Math.Max(AppWindow.TitleBar.RightInset / scale, CaptionButtonsWidth);
        AppTitleBar.Padding = new Thickness(12, 0, inset + 4, 0);
    }

    private async void OnRemoveSelection(object? sender, EventArgs e)
    {
        if (ContentFrame.Content is ApplicationsPage page) await page.RemoveSelectionAsync();
    }

    private void OnClearSelection(object? sender, EventArgs e)
    {
        if (ContentFrame.Content is ApplicationsPage page) page.ClearSelection();
    }

    private void OnSelectionSlotSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_selectionPanel is { } panel && !_sidebarCollapsed) panel.MaxHeight = Math.Max(0, e.NewSize.Height);
    }

    private void ShowSelectionPanel(bool show)
    {
        if (show && _selectionPanel is null)
        {
            _selectionPanel = new AppSelectionPanel { VerticalAlignment = VerticalAlignment.Bottom, MaxHeight = SelectionSlot.ActualHeight };
            _selectionPanel.RemoveRequested += OnRemoveSelection;
            _selectionPanel.ClearRequested += OnClearSelection;
            SelectionSlot.Children.Add(_selectionPanel);
            PlaceSelectionPanel();
        }
        if (_selectionPanel is { } panel) panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateFloatingSelection();
    }

    private void OnNavigationSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_selectingPreview || args.AddedItems.FirstOrDefault() is not ListViewItem item) return;
        SettingsNav.SelectedIndex = -1;
        Navigate((item.Tag as string) switch
        {
            "core" => typeof(CorePage),
            "organize" => typeof(OrganizeHubPage),
            "folders" => typeof(FoldersPage),
            "history" => typeof(HistoryPage),
            _ => typeof(ApplicationsPage),
        });
    }

    private void OnSettingsSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (args.AddedItems.Count == 0) return;
        Nav.SelectedIndex = -1;
        Navigate(typeof(SettingsPage));
    }

    private void OnPatchNotesClick(object sender, RoutedEventArgs e)
    {
        Nav.SelectedIndex = -1;
        SettingsNav.SelectedIndex = -1;
        Navigate(typeof(PatchNotesPage));
    }

    private async void Navigate(Type page) => await NavigateAsync(page);

    internal async Task OpenFolderPreviewAsync(string destination, string path)
    {
        if (destination is not ("organize" or "photos" or "videos")) throw new ArgumentOutOfRangeException(nameof(destination));
        Type page = typeof(OrganizeHubPage);
        ListViewItem item = Nav.Items.OfType<ListViewItem>().First(row => Equals(row.Tag, "organize"));
        SettingsNav.SelectedIndex = -1;
        _selectingPreview = true;
        try { Nav.SelectedItem = item; }
        finally { _selectingPreview = false; }

        int navigation = _navigation + 1;
        await NavigateAsync(page);
        if (AppClosing.Started || navigation != _navigation || ContentFrame.CurrentSourcePageType != page) return;
        if (ContentFrame.Content is OrganizeHubPage organize) await organize.OpenFolderFromScanAsync(destination, path);
    }

    private async Task NavigateAsync(Type page)
    {
        bool credits = page == typeof(CreditsPage);
        bool crossingCredits = credits || ContentFrame.CurrentSourcePageType == typeof(CreditsPage);
        Sidebar.Visibility = credits ? Visibility.Collapsed : Visibility.Visible;
        TitleBackButton.Visibility = credits ? Visibility.Visible : Visibility.Collapsed;
        PaneToggleButton.Visibility = credits ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.Visibility = credits || _update is null ? Visibility.Collapsed : Visibility.Visible;
        AdminButton.Visibility = credits || App.IsAdministrator ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(ContentFrame, credits ? 0 : 1);
        Grid.SetColumnSpan(ContentFrame, credits ? 2 : 1);
        ShowSelectionPanel(page == typeof(ApplicationsPage));

        int navigation = ++_navigation;
        if (ContentFrame.CurrentSourcePageType != page)
        {
            if (!crossingCredits && Motion.Enabled && ContentFrame.Content is UIElement current)
            {
                // The current page leaves first, so the change reads as one movement rather than a cut.
                _leaving = current;
                await Motion.Exit(current);
                if (navigation != _navigation) return; // A newer request decides what is shown.
            }
            // Pages arrive with Motion.Enter below, not with the frame's own transition.
            ContentFrame.Navigate(page, null, new SuppressNavigationTransitionInfo());
            // Sidebar destinations are peers. Retaining a navigation stack keeps
            // old pages and their native resources alive after every page switch.
            ContentFrame.BackStack.Clear();
            ContentFrame.ForwardStack.Clear();
            _leaving = null;
            if (crossingCredits)
            {
                // The credits canvas fades in place instead of sliding in, and so
                // does the page you return to from it.
                FadeIn(ContentFrame);
                if (credits) FadeIn(TitleBackButton);
            }
            else if (ContentFrame.Content is UIElement arriving)
            {
                Motion.Enter(arriving);
            }
        }
        else if (_leaving is { } stayed && ReferenceEquals(stayed, ContentFrame.Content))
        {
            // The request was for the page that had started to leave, so it comes back.
            _leaving = null;
            Motion.Enter(stayed);
        }
    }

    private void FadeIn(UIElement element)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(nameof(Visual.Opacity));
        if (!_uiSettings.AnimationsEnabled)
        {
            visual.Opacity = 1;
            return;
        }
        Compositor compositor = visual.Compositor;
        ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f)));
        fade.Duration = TimeSpan.FromMilliseconds(700);
        visual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    private void OnTitleBackClick(object sender, RoutedEventArgs e) => OpenSettings();

    public void OpenSettings()
    {
        SettingsNav.SelectedIndex = 0;
        Navigate(typeof(SettingsPage));
    }
    public void OpenCredits() => Navigate(typeof(CreditsPage));

    private void CenterOnScreen()
    {
        DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 work = area.WorkArea;
        SizeInt32 size = AppWindow.Size;
        AppWindow.Move(new PointInt32(
            work.X + Math.Max(0, (work.Width - size.Width) / 2),
            work.Y + Math.Max(0, (work.Height - size.Height) / 2)));
    }
}
