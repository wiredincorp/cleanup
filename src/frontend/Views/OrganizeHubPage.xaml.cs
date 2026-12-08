using System.Numerics;
using Cleanup.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Cleanup.Views;

/// <summary>
/// The Organize section: Files, Photos and Videos as tabs. A tab is built on its first visit and then kept, so
/// a folder under review is still there after looking at another tab. Switching slides the content left or right.
/// </summary>
public sealed partial class OrganizeHubPage : Page
{
    private static readonly string[] Keys = ["organize", "photos", "videos"];
    private readonly UIElement?[] _tabs = new UIElement?[Keys.Length];
    private int _current = -1;
    private int _switch;
    private double _swipe;
    private long _swipeQuietUntil;

    public OrganizeHubPage()
    {
        InitializeComponent();
        for (int i = 0; i < Keys.Length; i++)
        {
            int index = i;
            var accelerator = new KeyboardAccelerator { Key = VirtualKey.Number1 + i, Modifiers = VirtualKeyModifiers.Control };
            accelerator.Invoked += (_, args) => { args.Handled = true; Select(index); };
            KeyboardAccelerators.Add(accelerator);
        }
        foreach (var (key, step) in new[] { (VirtualKey.PageDown, 1), (VirtualKey.PageUp, -1) })
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
            accelerator.Invoked += (_, args) => { args.Handled = true; Step(step); };
            KeyboardAccelerators.Add(accelerator);
        }
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        // A sideways two-finger swipe on a touchpad moves between tabs, unless something inside scrolled with it.
        Host.PointerWheelChanged += OnHostWheel;
        int remembered = Array.IndexOf(Keys, SettingsService.Current.OrganizeTab);
        Tabs.SelectedIndex = remembered < 0 ? 0 : remembered;
    }

    /// <summary>The tab that is shown: organize, photos or videos.</summary>
    internal string CurrentTab => _current < 0 ? Keys[0] : Keys[_current];

    internal void Select(string key)
    {
        int index = Array.IndexOf(Keys, key);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(key));
        Select(index);
    }

    private void Select(int index)
    {
        if (index >= 0 && index < Tabs.Items.Count && Tabs.SelectedIndex != index) Tabs.SelectedIndex = index;
    }

    private void Step(int step) => Select(Math.Clamp(Math.Max(_current, 0) + step, 0, Keys.Length - 1));

    /// <summary>Shows a tab and opens a folder chosen in the disk analyzer in it.</summary>
    internal async Task OpenFolderFromScanAsync(string key, string path)
    {
        Select(key);
        switch (Ensure(Array.IndexOf(Keys, key)))
        {
            case OrganizePage files: await files.OpenFolderFromScanAsync(path); break;
            case MediaSortView media: await media.OpenFolderFromScanAsync(path); break;
        }
    }

    /// <summary>The Photos or Videos view, built if needed. Used by the release smoke test.</summary>
    internal MediaSortView MediaView(string key)
    {
        Select(key);
        return Ensure(Array.IndexOf(Keys, key)) as MediaSortView ?? throw new ArgumentOutOfRangeException(nameof(key));
    }

    private UIElement Ensure(int index)
    {
        if (_tabs[index] is { } existing) return existing;
        UIElement tab;
        if (index == 0)
        {
            var files = new OrganizePage();
            files.UseAsTab();
            tab = files;
        }
        else
        {
            var media = new MediaSortView { Media = Keys[index] };
            media.UseAsTab();
            tab = media;
        }
        tab.Visibility = Visibility.Collapsed;
        _tabs[index] = tab;
        Host.Children.Add(tab);
        return tab;
    }

    private async void OnTabChanged(object sender, SelectionChangedEventArgs args)
    {
        int index = Tabs.SelectedIndex;
        if (index < 0)
        {
            // A segmented control always has one segment chosen.
            Tabs.SelectedIndex = Math.Max(_current, 0);
            return;
        }
        if (index == _current) return;
        int previous = _current;
        _current = index;
        int switching = ++_switch;
        SettingsService.Remember(settings => settings.OrganizeTab = Keys[index]);

        UIElement arriving = Ensure(index);
        UIElement? leaving = previous >= 0 ? _tabs[previous] : null;
        // Later tabs sit to the right: moving to one, the content travels left, and back again.
        float direction = previous < 0 ? 0 : Math.Sign(index - previous);
        MoveThumb(index, animate: previous >= 0);
        arriving.Visibility = Visibility.Visible;
        if (leaving is not null && Motion.Enabled)
        {
            Canvas.SetZIndex(arriving, 1);
            Canvas.SetZIndex(leaving, 0);
            Motion.SlideIn(arriving, direction * 48);
            await Motion.SlideOut(leaving, -direction * 32);
            if (switching != _switch && _current == previous) return;
        }
        else if (previous < 0) Motion.Enter(arriving);
        if (leaving is not null && _current != previous) leaving.Visibility = Visibility.Collapsed;
    }

    private void MoveThumb(int index, bool animate)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(Thumb);
        ElementCompositionPreview.SetIsTranslationEnabled(Thumb, true);
        var target = new Vector3((float)(index * Thumb.Width), 0, 0);
        visual.StopAnimation("Translation");
        if (!animate || !Motion.Enabled)
        {
            visual.Properties.InsertVector3("Translation", target);
            return;
        }
        Compositor compositor = visual.Compositor;
        Vector3KeyFrameAnimation glide = compositor.CreateVector3KeyFrameAnimation();
        glide.InsertExpressionKeyFrame(0f, "this.StartingValue");
        glide.InsertKeyFrame(1f, target, compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f)));
        glide.Duration = TimeSpan.FromMilliseconds(280);
        visual.StartAnimation("Translation", glide);
    }

    private void OnHostWheel(object sender, PointerRoutedEventArgs e)
    {
        PointerPointProperties wheel = e.GetCurrentPoint(Host).Properties;
        if (!wheel.IsHorizontalMouseWheel || e.KeyModifiers != VirtualKeyModifiers.None) return;
        long now = Environment.TickCount64;
        if (now < _swipeQuietUntil) return;
        _swipe += wheel.MouseWheelDelta;
        if (Math.Abs(_swipe) < 360) return;
        // Wheel delta is positive when swiping toward the right-hand tab.
        Step(_swipe > 0 ? 1 : -1);
        _swipe = 0;
        _swipeQuietUntil = now + 600;
    }
}
