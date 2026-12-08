using System.Numerics;
using Cleanup.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Cleanup.Views;

/// <summary>
/// The first-run welcome tour, filling the window. Every movement is a composition keyframe animation of opacity,
/// translation, rotation or scale, so it runs on the compositor thread at the display's refresh rate, whatever the
/// UI thread is doing. With Windows "Animation effects" off, steps only crossfade and the illustration stays still.
/// </summary>
public sealed partial class OnboardingOverlay : UserControl
{
    /// <summary>The disk analyzer's name in the sidebar. Change it here when the section is renamed.</summary>
    internal const string DiskAnalyzerSection = "Disk analyzer";

    private sealed record Step(string Section, string SectionGlyph, string Heading, string Body, string[] Points, string[] Satellites);

    private static readonly Step[] Steps =
    [
        new("Quick tour", "", "Welcome to cleanup",
            "Free up space, remove apps cleanly and tidy your folders. Here’s a quick look at each part of the app.",
            ["See where your space goes", "Remove apps and what they leave behind", "Use the arrow keys to move, or Esc to skip"],
            ["", "", "", ""]),
        new("Core", "", "Your drives at a glance",
            "Core adds up every drive, so you can see how much space is used and free in one place.",
            ["Local, removable and network drives", "Used and free space for each drive", "A good place to start"],
            ["", "", "", ""]),
        new("Applications", "", "Remove apps cleanly",
            "See every installed app with its size, install date and last use. Remove several at once, then review what they left behind.",
            ["Sort by size, date or drive", "Remove several apps in one go", "Review leftovers after a removal"],
            ["", "", "", ""]),
        new("Organize","", "Tidy folders, photos and videos",
            "Organize has three tabs. Files previews how a folder will be sorted before anything moves; Photos and Videos show your media in a gallery and sort it by the date it was taken.",
            ["Switch tabs with Ctrl+1, 2 and 3", "Sort into year, month or day folders", "Undo any move from History"],
            ["", "", "", ""]),
        new(DiskAnalyzerSection, "", "Find what fills your drives",
            "Scan this PC, a drive or a folder to see what takes the most space, as a list or a map of blocks sized by space used.",
            ["Biggest folders and files first", "See which file types use the most space", "Keep scanning in the background"],
            ["", "", "", ""]),
        new("History", "", "Every change in one place",
            "History lists app removals, leftover cleanups and file moves. Sorting done in any Organize tab can be undone here.",
            ["Filter by type or status", "Undo file moves", "See exactly what changed"],
            ["", "", "", ""]),
        new("Settings", "", "Make it yours",
            "Pick a theme, window background and accent color, add game folders, or run cleanup as administrator.",
            ["Light, dark or follow Windows", "Your own accent color and tint", "Replay this tour any time from Settings"],
            ["", "", "", ""]),
    ];

    // The dots are 6 px wide with 10 px between them, inside an 8 px margin. The 20 px pill is centered on one.
    private const float DotPitch = 16, DotInset = 8 + 3 - 10;

    private static readonly TimeSpan StepExit = TimeSpan.FromMilliseconds(130);

    private readonly UISettings _ui = new();
    private readonly AccessibilitySettings _accessibility = new();
    private readonly Compositor _compositor;
    private readonly List<(Visual Visual, string Property)> _ambient = [];
    private readonly UIElement[] _satellites, _points, _sparkles, _rings;
    private int _index;
    private int _transition;
    private float _logoTurns;
    private bool _opened, _closing;

    /// <summary>Raised once the tour has faded out. It is already marked completed by then.</summary>
    public event EventHandler? Dismissed;

    public OnboardingOverlay()
    {
        InitializeComponent();
        _compositor = VisualOf(this).Compositor;
        _satellites = [SatelliteA, SatelliteB, SatelliteC, SatelliteD];
        _points = [Point1, Point2, Point3];
        _sparkles = [Sparkle1, Sparkle2, Sparkle3, Sparkle4, Sparkle5, Sparkle6, Sparkle7];
        _rings = [Ring1, Ring2, Ring3];

        var dotStyle = (Style)Resources["DotStyle"];
        for (int i = 0; i < Steps.Length; i++) Dots.Children.Add(new Ellipse { Style = dotStyle });

        // Translation must be enabled before it is animated, stopped or reset, or composition throws.
        foreach (UIElement element in (UIElement[])[Stage, TextPanel, DiscGroup, Disc, DotIndicator, BlobA, BlobB, BlobC, .. _satellites, .. _points])
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        // Held invisible from the first frame; Open fades it in.
        VisualOf(Root).Opacity = 0;
        VisualOf(Disc).CenterPoint = new Vector3(84, 84, 0);
        VisualOf(DotIndicator).CenterPoint = new Vector3(10, 3, 0);
        foreach (UIElement ring in _rings)
        {
            VisualOf(ring).CenterPoint = new Vector3(100, 100, 0);
            VisualOf(ring).Opacity = 0;
        }
        foreach (UIElement satellite in _satellites) VisualOf(satellite).CenterPoint = new Vector3(26, 26, 0);
        foreach (UIElement sparkle in _sparkles)
        {
            VisualOf(sparkle).CenterPoint = new Vector3(3, 3, 0);
            VisualOf(sparkle).Opacity = 0.45f;
        }
        ApplyColors();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ui.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
        if (_opened) return;
        _opened = true;
        ApplyStep(Steps[0]);
        UpdateChrome(animate: false);
        Open();
        NextButton.Focus(FocusState.Programmatic);
        Announce();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _ui.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
        StopAmbient();
    }

    private void OnAnimationsEnabledChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            StartAmbient();
            UpdateChrome(animate: false);
        });

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e) =>
        VisualOf(Stage).CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);

    /// <summary>The background light is the accent color fading to nothing. High contrast leaves the surface plain.</summary>
    private void ApplyColors()
    {
        bool plain = _accessibility.HighContrast;
        AppSettings settings = SettingsService.Current;
        Color accent = (settings.UseCustomAccent ? AccentService.ParseHex(settings.CustomAccent) : null) ?? AccentService.WindowsAccent;
        foreach (Ellipse blob in (Ellipse[])[BlobA, BlobB, BlobC])
        {
            blob.Visibility = plain ? Visibility.Collapsed : Visibility.Visible;
            var light = new RadialGradientBrush();
            light.GradientStops.Add(new GradientStop { Offset = 0, Color = Color.FromArgb(0x90, accent.R, accent.G, accent.B) });
            light.GradientStops.Add(new GradientStop { Offset = 0.55, Color = Color.FromArgb(0x30, accent.R, accent.G, accent.B) });
            light.GradientStops.Add(new GradientStop { Offset = 1, Color = Color.FromArgb(0, accent.R, accent.G, accent.B) });
            blob.Fill = light;
        }
    }

    // ---- Steps -------------------------------------------------------------------------------------------

    private void ApplyStep(Step step)
    {
        SectionGlyph.Glyph = step.SectionGlyph;
        SectionText.Text = step.Section;
        HeadingText.Text = step.Heading;
        BodyText.Text = step.Body;
        Point1Text.Text = step.Points[0];
        Point2Text.Text = step.Points[1];
        Point3Text.Text = step.Points[2];
        SatelliteAIcon.Glyph = step.Satellites[0];
        SatelliteBIcon.Glyph = step.Satellites[1];
        SatelliteCIcon.Glyph = step.Satellites[2];
        SatelliteDIcon.Glyph = step.Satellites[3];
    }

    private void UpdateChrome(bool animate)
    {
        bool last = _index == Steps.Length - 1;
        if (_index == 0 && BackButton.FocusState != FocusState.Unfocused) NextButton.Focus(FocusState.Keyboard);
        BackButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = last ? "Get started" : "Next";
        AutomationProperties.SetName(NextButton, last ? "Finish tour" : "Next step");
        AutomationProperties.SetName(Progress, $"Step {_index + 1} of {Steps.Length}");

        Visual pill = VisualOf(DotIndicator);
        var target = new Vector3(DotInset + _index * DotPitch, 0, 0);
        pill.StopAnimation("Translation");
        pill.StopAnimation(nameof(Visual.Scale));
        if (!animate || !Motion.Enabled)
        {
            pill.Properties.InsertVector3("Translation", target);
            pill.Scale = Vector3.One;
            return;
        }
        Vector3KeyFrameAnimation slide = _compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1f, target, Ease(0.3f, 0f, 0f, 1f));
        slide.Duration = TimeSpan.FromMilliseconds(420);
        pill.StartAnimation("Translation", slide);
        // The pill stretches while it travels and settles back, so the move reads as one gesture.
        Vector3KeyFrameAnimation stretch = _compositor.CreateVector3KeyFrameAnimation();
        stretch.InsertKeyFrame(0.35f, new Vector3(1.7f, 0.85f, 1f), Ease(0.3f, 0f, 0.6f, 1f));
        stretch.InsertKeyFrame(1f, Vector3.One, Ease(0.2f, 0f, 0f, 1f));
        stretch.Duration = TimeSpan.FromMilliseconds(420);
        pill.StartAnimation(nameof(Visual.Scale), stretch);
    }

    private async void GoTo(int target)
    {
        if (_closing || target < 0 || target >= Steps.Length || target == _index) return;
        int direction = target > _index ? 1 : -1;
        _index = target;
        int transition = ++_transition;
        UpdateChrome(animate: true);
        Announce();
        SpinLogo(direction);
        ExitStep(direction);
        await Task.Delay(StepExit);
        // A newer press decides what is shown; it starts from wherever this one left off.
        if (transition != _transition || _closing) return;
        ApplyStep(Steps[_index]);
        EnterStep(direction, TimeSpan.Zero);
    }

    private void Next()
    {
        if (_index == Steps.Length - 1) Close();
        else GoTo(_index + 1);
    }

    /// <summary>The logo turns a full circle in the direction of travel, so it always lands upright.</summary>
    private void SpinLogo(int direction)
    {
        if (!Motion.Enabled) return;
        _logoTurns += direction;
        ScalarKeyFrameAnimation spin = _compositor.CreateScalarKeyFrameAnimation();
        spin.InsertKeyFrame(1f, _logoTurns * 360f, Ease(0.6f, 0f, 0.2f, 1f));
        Start(Disc, nameof(Visual.RotationAngleInDegrees), spin, TimeSpan.FromMilliseconds(760), default);
        Vector3KeyFrameAnimation dip = _compositor.CreateVector3KeyFrameAnimation();
        dip.InsertKeyFrame(0.35f, new Vector3(0.86f, 0.86f, 1f), Ease(0.4f, 0f, 0.6f, 1f));
        dip.InsertKeyFrame(1f, Vector3.One, Overshoot());
        Start(Disc, nameof(Visual.Scale), dip, TimeSpan.FromMilliseconds(760), default);
    }

    private void ExitStep(int direction)
    {
        if (!Motion.Enabled)
        {
            foreach (UIElement element in (UIElement[])[TextPanel, .. _satellites]) Fade(element, null, 0, StepExit);
            return;
        }
        Fade(TextPanel, null, 0, StepExit, Depart());
        Move(TextPanel, null, new Vector3(-direction * 32, 0, 0), StepExit, Depart());
        foreach (UIElement satellite in _satellites)
        {
            Fade(satellite, null, 0, StepExit, Depart());
            Grow(satellite, null, 0.6f, StepExit, Depart());
        }
    }

    /// <summary>Brings the current step in. <paramref name="direction"/> is 0 when the tour first opens.</summary>
    private void EnterStep(int direction, TimeSpan delay)
    {
        if (!Motion.Enabled)
        {
            // Crossfade only: everything stays where it is.
            TimeSpan fade = TimeSpan.FromMilliseconds(180);
            foreach (UIElement element in (UIElement[])[TextPanel, Disc, .. _satellites, .. _points])
            {
                Visual visual = VisualOf(element);
                visual.StopAnimation("Translation");
                visual.StopAnimation(nameof(Visual.Scale));
                visual.StopAnimation(nameof(Visual.Opacity));
                visual.StopAnimation(nameof(Visual.RotationAngleInDegrees));
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
                visual.RotationAngleInDegrees = 0;
                visual.Opacity = 1;
            }
            _logoTurns = 0;
            // The points sit inside the text panel, so they fade with it. The logo stays put between steps.
            Fade(TextPanel, 0, 1, fade, delay: delay);
            if (direction == 0) Fade(Disc, 0, 1, fade, delay: delay);
            foreach (UIElement satellite in _satellites) Fade(satellite, 0, 1, fade, delay: delay);
            return;
        }

        var from = direction == 0 ? new Vector3(0, 16, 0) : new Vector3(direction * 48, 0, 0);
        Fade(TextPanel, 0, 1, TimeSpan.FromMilliseconds(280), Arrive(), delay);
        Move(TextPanel, from, Vector3.Zero, TimeSpan.FromMilliseconds(440), Arrive(), delay);
        for (int i = 0; i < _points.Length; i++)
        {
            TimeSpan after = delay + TimeSpan.FromMilliseconds(90 + i * 55);
            Fade(_points[i], 0, 1, TimeSpan.FromMilliseconds(260), Arrive(), after);
            Move(_points[i], new Vector3(direction == 0 ? 0 : direction * 20, 8, 0), Vector3.Zero, TimeSpan.FromMilliseconds(400), Arrive(), after);
        }

        if (direction == 0)
        {
            // The logo arrives with a half turn and a little overshoot.
            Fade(Disc, 0, 1, TimeSpan.FromMilliseconds(240), Arrive(), delay);
            Grow(Disc, 0.4f, 1f, TimeSpan.FromMilliseconds(700), Overshoot(), delay);
            ScalarKeyFrameAnimation turn = _compositor.CreateScalarKeyFrameAnimation();
            turn.InsertKeyFrame(0f, -180f);
            turn.InsertKeyFrame(1f, 0f, Ease(0.2f, 0f, 0f, 1f));
            Start(Disc, nameof(Visual.RotationAngleInDegrees), turn, TimeSpan.FromMilliseconds(900), delay);
        }
        for (int i = 0; i < _satellites.Length; i++)
        {
            TimeSpan after = delay + TimeSpan.FromMilliseconds((direction == 0 ? 260 : 120) + i * 70);
            Fade(_satellites[i], 0, 1, TimeSpan.FromMilliseconds(220), Arrive(), after);
            Grow(_satellites[i], 0.4f, 1f, TimeSpan.FromMilliseconds(520), Overshoot(), after);
        }
    }

    private void Announce()
    {
        Step step = Steps[_index];
        string text = $"Step {_index + 1} of {Steps.Length}: {step.Heading}. {step.Body} {string.Join(". ", step.Points)}.";
        AutomationProperties.SetHelpText(this, text);
        AutomationPeer? peer = FrameworkElementAutomationPeer.FromElement(this) ?? FrameworkElementAutomationPeer.CreatePeerForElement(this);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.ImportantMostRecent, text, "CleanupOnboardingStep");
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new OverlayAutomationPeer(this);

    /// <summary>Exposes the tour as one named dialog, so screen readers announce it and stay inside it.</summary>
    private sealed partial class OverlayAutomationPeer(OnboardingOverlay owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Window;
        protected override string GetClassNameCore() => nameof(OnboardingOverlay);
        protected override bool IsDialogCore() => true;
    }

    // ---- Opening and closing ------------------------------------------------------------------------------

    private void Open()
    {
        bool motion = Motion.Enabled;
        Fade(Root, 0, 1, TimeSpan.FromMilliseconds(motion ? 320 : 200), Arrive());
        if (motion) Grow(Stage, 0.97f, 1f, TimeSpan.FromMilliseconds(640), Arrive());
        EnterStep(0, TimeSpan.FromMilliseconds(motion ? 120 : 0));
        StartAmbient();
    }

    // Awaited here so a failure reaches the app's unhandled-error report instead of vanishing with the task.
    private async void Close() => await CloseAsync();

    /// <summary>Marks the tour completed, fades it out to reveal the app, then raises <see cref="Dismissed"/>.</summary>
    public async Task CloseAsync()
    {
        if (_closing) return;
        _closing = true;
        _transition++;
        SettingsService.Remember(settings => settings.OnboardingCompleted = true);
        IsHitTestVisible = false;
        bool motion = Motion.Enabled;
        if (motion)
        {
            // The tour lifts toward the viewer as it fades, opening onto the app behind it.
            Fade(Stage, null, 0, TimeSpan.FromMilliseconds(220), Depart());
            Grow(Stage, null, 1.05f, TimeSpan.FromMilliseconds(320), Depart());
        }
        Fade(Root, null, 0, TimeSpan.FromMilliseconds(motion ? 300 : 180), Depart(), TimeSpan.FromMilliseconds(motion ? 60 : 0));
        await Task.Delay(TimeSpan.FromMilliseconds(motion ? 400 : 220));
        StopAmbient();
        Visual root = VisualOf(Root);
        root.StopAnimation(nameof(Visual.Opacity));
        root.Opacity = 0;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    // ---- Input -------------------------------------------------------------------------------------------

    private void OnNextClick(object sender, RoutedEventArgs e) => Next();

    private void OnBackClick(object sender, RoutedEventArgs e) => GoTo(_index - 1);

    private void OnSkipClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                e.Handled = true;
                Close();
                break;
            case VirtualKey.Right or VirtualKey.PageDown:
                e.Handled = true;
                if (_index < Steps.Length - 1) GoTo(_index + 1);
                break;
            case VirtualKey.Left or VirtualKey.PageUp:
                e.Handled = true;
                GoTo(_index - 1);
                break;
            case VirtualKey.Enter:
                // A focused button acts on Enter itself: Skip skips, Back goes back.
                if (FocusManager.GetFocusedElement(XamlRoot) is ButtonBase) return;
                e.Handled = true;
                Next();
                break;
        }
    }

    // ---- Ambient motion: looping compositor animations, started once and left to run ----------------------

    private void StartAmbient()
    {
        StopAmbient();
        if (!Motion.Enabled) return;

        // Rings pulse out from the logo, one after another.
        for (int i = 0; i < _rings.Length; i++)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(i * 1000);
            Vector3KeyFrameAnimation scale = _compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.84f, 0.84f, 1f));
            scale.InsertKeyFrame(1f, new Vector3(1.42f, 1.42f, 1f), Ease(0.1f, 0.5f, 0.3f, 1f));
            ScalarKeyFrameAnimation fade = _compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(0.12f, 0.5f);
            fade.InsertKeyFrame(1f, 0f, Ease(0.4f, 0f, 0.6f, 1f));
            Loop(_rings[i], nameof(Visual.Scale), scale, 3000, delay);
            Loop(_rings[i], nameof(Visual.Opacity), fade, 3000, delay);
        }

        Loop(DiscGroup, "Translation", Bob(7), 3800, TimeSpan.Zero);
        int[] periods = [3000, 3400, 2800, 3200];
        for (int i = 0; i < _satellites.Length; i++)
            Loop(_satellites[i], "Translation", Bob(6), periods[i], TimeSpan.FromMilliseconds(500 + i * 400));

        int[] twinkles = [2200, 2900, 2500, 3100, 2700, 2400, 3300];
        for (int i = 0; i < _sparkles.Length; i++)
        {
            ScalarKeyFrameAnimation fade = _compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0.15f);
            fade.InsertKeyFrame(0.5f, 0.85f, Smooth());
            fade.InsertKeyFrame(1f, 0.15f, Smooth());
            Vector3KeyFrameAnimation scale = _compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.6f, 0.6f, 1f));
            scale.InsertKeyFrame(0.5f, new Vector3(1.2f, 1.2f, 1f), Smooth());
            scale.InsertKeyFrame(1f, new Vector3(0.6f, 0.6f, 1f), Smooth());
            TimeSpan delay = TimeSpan.FromMilliseconds(i * 330);
            Loop(_sparkles[i], nameof(Visual.Opacity), fade, twinkles[i], delay);
            Loop(_sparkles[i], nameof(Visual.Scale), scale, twinkles[i], delay);
        }

        Loop(BlobA, "Translation", Drift(new Vector3(70, 36, 0), new Vector3(-24, 60, 0)), 16000, TimeSpan.Zero);
        Loop(BlobB, "Translation", Drift(new Vector3(-60, -30, 0), new Vector3(30, -56, 0)), 19000, TimeSpan.Zero);
        Loop(BlobC, "Translation", Drift(new Vector3(-50, 40, 0), new Vector3(40, 20, 0)), 23000, TimeSpan.Zero);
    }

    private void StopAmbient()
    {
        foreach (var (visual, property) in _ambient) visual.StopAnimation(property);
        _ambient.Clear();
        foreach (UIElement ring in _rings) VisualOf(ring).Opacity = 0;
        foreach (UIElement sparkle in _sparkles)
        {
            VisualOf(sparkle).Opacity = 0.45f;
            VisualOf(sparkle).Scale = Vector3.One;
        }
        foreach (UIElement element in (UIElement[])[DiscGroup, BlobA, BlobB, BlobC, .. _satellites])
            VisualOf(element).Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private void Loop(UIElement element, string property, KeyFrameAnimation animation, int periodMs, TimeSpan delay)
    {
        animation.Duration = TimeSpan.FromMilliseconds(periodMs);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        animation.DelayTime = delay;
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        Visual visual = VisualOf(element);
        visual.StartAnimation(property, animation);
        _ambient.Add((visual, property));
    }

    private Vector3KeyFrameAnimation Bob(float height)
    {
        Vector3KeyFrameAnimation bob = _compositor.CreateVector3KeyFrameAnimation();
        bob.InsertKeyFrame(0f, Vector3.Zero);
        bob.InsertKeyFrame(0.5f, new Vector3(0, -height, 0), Smooth());
        bob.InsertKeyFrame(1f, Vector3.Zero, Smooth());
        return bob;
    }

    private Vector3KeyFrameAnimation Drift(Vector3 first, Vector3 second)
    {
        Vector3KeyFrameAnimation drift = _compositor.CreateVector3KeyFrameAnimation();
        drift.InsertKeyFrame(0f, Vector3.Zero);
        drift.InsertKeyFrame(0.33f, first, Smooth());
        drift.InsertKeyFrame(0.66f, second, Smooth());
        drift.InsertKeyFrame(1f, Vector3.Zero, Smooth());
        return drift;
    }

    // ---- Composition helpers -----------------------------------------------------------------------------

    private static Visual VisualOf(UIElement element) => ElementCompositionPreview.GetElementVisual(element);

    private CompositionEasingFunction Ease(float x1, float y1, float x2, float y2) =>
        _compositor.CreateCubicBezierEasingFunction(new Vector2(x1, y1), new Vector2(x2, y2));

    // The same curves as Motion: arrivals decelerate into place, departures accelerate away.
    private CompositionEasingFunction Arrive() => Ease(0.2f, 0f, 0f, 1f);
    private CompositionEasingFunction Depart() => Ease(0.4f, 0f, 1f, 1f);
    private CompositionEasingFunction Overshoot() => Ease(0.34f, 1.45f, 0.64f, 1f);
    private CompositionEasingFunction Smooth() => Ease(0.45f, 0f, 0.55f, 1f);

    /// <summary>Animates opacity. A null <paramref name="from"/> starts from wherever it is now.</summary>
    private void Fade(UIElement element, float? from, float to, TimeSpan duration, CompositionEasingFunction? easing = null, TimeSpan delay = default)
    {
        ScalarKeyFrameAnimation animation = _compositor.CreateScalarKeyFrameAnimation();
        if (from is float start) animation.InsertKeyFrame(0f, start);
        animation.InsertKeyFrame(1f, to, easing ?? Smooth());
        Start(element, nameof(Visual.Opacity), animation, duration, delay);
    }

    private void Move(UIElement element, Vector3? from, Vector3 to, TimeSpan duration, CompositionEasingFunction easing, TimeSpan delay = default)
    {
        Vector3KeyFrameAnimation animation = _compositor.CreateVector3KeyFrameAnimation();
        if (from is Vector3 start) animation.InsertKeyFrame(0f, start);
        animation.InsertKeyFrame(1f, to, easing);
        Start(element, "Translation", animation, duration, delay);
    }

    private void Grow(UIElement element, float? from, float to, TimeSpan duration, CompositionEasingFunction easing, TimeSpan delay = default)
    {
        Vector3KeyFrameAnimation animation = _compositor.CreateVector3KeyFrameAnimation();
        if (from is float start) animation.InsertKeyFrame(0f, new Vector3(start, start, 1f));
        animation.InsertKeyFrame(1f, new Vector3(to, to, 1f), easing);
        Start(element, nameof(Visual.Scale), animation, duration, delay);
    }

    private static void Start(UIElement element, string property, KeyFrameAnimation animation, TimeSpan duration, TimeSpan delay)
    {
        animation.Duration = duration;
        if (delay > TimeSpan.Zero)
        {
            animation.DelayTime = delay;
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        VisualOf(element).StartAnimation(property, animation);
    }
}

/// <summary>The step dots. Panels have no automation peer, so this one reports "Step N of M" by name.</summary>
public sealed partial class OnboardingProgress : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ProgressAutomationPeer(this);

    private sealed partial class ProgressAutomationPeer(OnboardingProgress owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override string GetClassNameCore() => nameof(OnboardingProgress);
    }
}
