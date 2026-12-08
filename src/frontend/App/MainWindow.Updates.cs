using System.Diagnostics;
using System.Numerics;
using Cleanup.Services;
using Cleanup.Views;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace Cleanup;

/// <summary>
/// The sidebar logo doubles as the update button: a click checks GitHub, the newer release downloads in the
/// background while the logo turns, and the next click (or the title bar's pill) restarts into it.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan UpToDateShown = TimeSpan.FromSeconds(4);
    private bool _logoTurning;
    private int _statusShown;

    private void OnUpdaterChanged(Updater.Status status) =>
        DispatcherQueue.TryEnqueue(() => { if (!AppClosing.Started) ShowUpdateStatus(status); });

    private static bool ShowsUpdateButton(Updater.Status status) => status.Stage is Updater.Stage.Ready or Updater.Stage.Available;

    private async void OnBrandClick(object sender, RoutedEventArgs e)
    {
        switch (Updater.Current.Stage)
        {
            case Updater.Stage.Checking or Updater.Stage.Downloading:
                break;
            case Updater.Stage.Ready or Updater.Stage.Available:
                await ApplyUpdateAsync();
                break;
            default:
                await Updater.CheckAsync(quiet: false);
                break;
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await ApplyUpdateAsync();

    /// <summary>Restarts into a downloaded update, or opens the release page when this copy can't update itself.</summary>
    internal async Task ApplyUpdateAsync()
    {
        Updater.Status status = Updater.Current;
        if (status.Stage == Updater.Stage.Available && status.Release is { } release)
        {
            await Windows.System.Launcher.LaunchUriAsync(release.Page);
            return;
        }
        if (status.Stage != Updater.Stage.Ready) return;
        try
        {
            ProcessStartInfo start = Updater.PrepareInstall();
            ShowUpdateStatus(status with { Stage = Updater.Stage.Ready }, restarting: true);
            App.RestartForUpdate(start);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ShowUpdateStatus(new Updater.Status(Updater.Stage.Failed, status.Release, Error: $"The update couldn't be installed: {error.Message}"));
        }
    }

    /// <summary>Checks once, a few seconds after launch, so the network never competes with the first page.</summary>
    internal async void CheckForUpdatesInBackground()
    {
        if (AppEnvironment.IsPackaged || AppEnvironment.IsTestCopy || !SettingsService.Current.CheckForUpdatesAutomatically) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), AppClosing.Token);
            await Updater.CheckAsync(quiet: true);
        }
        catch (OperationCanceledException) { /* Closing. */ }
    }

    private void ShowUpdateStatus(Updater.Status status, bool restarting = false)
    {
        int shown = ++_statusShown;
        string current = Updater.Version.ToString();
        string next = status.Release?.Version.ToString() ?? "";
        (string? line, string tip) = status.Stage switch
        {
            Updater.Stage.Checking => ("Checking for updates…", "Checking GitHub for a newer version of cleanup."),
            Updater.Stage.Downloading => ($"Downloading {next} · {status.Progress:P0}", $"Downloading cleanup {next}. You can keep working."),
            Updater.Stage.Ready when restarting => ("Restarting…", $"Restarting into cleanup {next}."),
            Updater.Stage.Ready => ("Restart to update", $"cleanup {next} is downloaded. Click to restart and update from {current}."),
            Updater.Stage.Available => ($"{next} available", $"cleanup {next} is available. Click to open the release page."),
            Updater.Stage.UpToDate => ("Up to date", $"cleanup {current} is the newest version."),
            Updater.Stage.Failed => ("Update failed · retry", (status.Error ?? "The update failed.") + " Click to try again."),
            _ => (null, $"cleanup {current}. Click to check for updates."),
        };
        UpdateStatusText.Text = line ?? "";
        UpdateStatusText.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateProgress.Visibility = status.Stage == Updater.Stage.Downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = status.Progress <= 0;
        UpdateProgress.Value = status.Progress;
        UpdateBadge.Visibility = ShowsUpdateButton(status) ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(BrandButton, tip);
        AutomationProperties.SetName(BrandButton, line is null ? "Check for updates" : $"{line}. {tip}");
        AutomationProperties.SetHelpText(BrandButton, tip);
        TurnLogo(status.Stage is Updater.Stage.Checking or Updater.Stage.Downloading || restarting);

        bool wasShown = UpdateButton.Visibility == Visibility.Visible;
        bool show = ShowsUpdateButton(status) && ContentFrame.CurrentSourcePageType != typeof(CreditsPage);
        UpdateText.Text = status.Stage == Updater.Stage.Ready ? "Restart to update" : "Update";
        ToolTipService.SetToolTip(UpdateButton, tip);
        AutomationProperties.SetName(UpdateButton, status.Stage == Updater.Stage.Ready ? $"Restart to update to cleanup {next}" : $"cleanup {next} is available");
        UpdateButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && !wasShown) Motion.PopIn(UpdateButton, TimeSpan.Zero);

        // "Up to date" is a passing confirmation; the logo goes back to its usual look afterwards.
        if (status.Stage == Updater.Stage.UpToDate) _ = HideUpToDateAsync(shown);
    }

    private async Task HideUpToDateAsync(int shown)
    {
        try { await Task.Delay(UpToDateShown, AppClosing.Token); }
        catch (OperationCanceledException) { return; }
        if (shown == _statusShown && Updater.Current.Stage == Updater.Stage.UpToDate) ShowUpdateStatus(new Updater.Status(Updater.Stage.Idle));
    }

    /// <summary>Turns the logo on the compositor while cleanup is checking or downloading. Still when animations are off.</summary>
    private void TurnLogo(bool turn)
    {
        if (turn == _logoTurning) return;
        _logoTurning = turn;
        Visual visual = ElementCompositionPreview.GetElementVisual(BrandLogo);
        visual.CenterPoint = new Vector3((float)BrandLogo.Width / 2, (float)BrandLogo.Height / 2, 0);
        Compositor compositor = visual.Compositor;
        if (turn && Motion.Enabled)
        {
            ScalarKeyFrameAnimation spin = compositor.CreateScalarKeyFrameAnimation();
            spin.InsertKeyFrame(0, 0);
            spin.InsertKeyFrame(1, 360, compositor.CreateLinearEasingFunction());
            spin.Duration = TimeSpan.FromMilliseconds(1400);
            spin.IterationBehavior = AnimationIterationBehavior.Forever;
            visual.StartAnimation("RotationAngleInDegrees", spin);
            return;
        }
        visual.StopAnimation("RotationAngleInDegrees");
        if (!Motion.Enabled)
        {
            visual.RotationAngleInDegrees = 0;
            return;
        }
        // Finish the turn instead of snapping back upright.
        float angle = visual.RotationAngleInDegrees % 360;
        ScalarKeyFrameAnimation settle = compositor.CreateScalarKeyFrameAnimation();
        settle.InsertKeyFrame(0, angle);
        settle.InsertKeyFrame(1, 360, compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0), new Vector2(0, 1)));
        settle.Duration = TimeSpan.FromMilliseconds(Math.Max(200, (360 - angle) / 360 * 900));
        visual.StartAnimation("RotationAngleInDegrees", settle);
    }
}
