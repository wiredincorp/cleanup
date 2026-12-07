using Cleanup.Services;
using Cleanup.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Cleanup;

/// <summary>
/// Layers the welcome tour over the whole window. It only adds a child on top of the root grid, so the
/// window's own layout, navigation and title bar are untouched while it is open.
/// </summary>
public sealed partial class MainWindow
{
    private OnboardingOverlay? _onboarding;

    /// <summary>Opens the tour once the window has loaded and drawn its first page. Used on first launch.</summary>
    internal void ShowOnboardingWhenLoaded()
    {
        if (RootGrid.IsLoaded)
        {
            QueueOnboarding();
            return;
        }
        RootGrid.Loaded += OnRootLoaded;

        void OnRootLoaded(object sender, RoutedEventArgs e)
        {
            RootGrid.Loaded -= OnRootLoaded;
            QueueOnboarding();
        }
    }

    // Low priority lets the first page finish loading before the tour starts fading in.
    private void QueueOnboarding() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ShowOnboarding);

    /// <summary>Opens the tour now, unless it is already open. Settings uses this to replay it.</summary>
    internal void ShowOnboarding()
    {
        if (_onboarding is not null || AppClosing.Started) return;
        // Focus returns where it was, such as the Settings button that replayed the tour.
        Control? returnFocus = RootGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var overlay = new OnboardingOverlay();
        Grid.SetRowSpan(overlay, Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(overlay, Math.Max(1, RootGrid.ColumnDefinitions.Count));
        overlay.Dismissed += (_, _) =>
        {
            RootGrid.Children.Remove(overlay);
            _onboarding = null;
            if (returnFocus is { IsLoaded: true } && returnFocus.Focus(FocusState.Programmatic)) return;
            if (FocusManager.FindFirstFocusableElement(RootGrid) is Control first) first.Focus(FocusState.Programmatic);
        };
        _onboarding = overlay;
        RootGrid.Children.Add(overlay);
    }
}
