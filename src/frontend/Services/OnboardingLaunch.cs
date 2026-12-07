namespace Cleanup.Services;

/// <summary>
/// Decides whether the welcome tour opens when the main window starts. It opens once, on the first normal
/// launch, and never in automated runs, where it would sit over the window the scripts are driving.
/// </summary>
internal static class OnboardingLaunch
{
    /// <summary>Opens the tour even when it was completed, or in a test profile. For screenshots and UI checks.</summary>
    public const string ShowFlag = "--show-onboarding";

    /// <summary>Keeps the tour closed for this launch without marking it completed.</summary>
    public const string HideFlag = "--no-onboarding";

    // Every automated launch passes at least one of these: the self-test and release smoke modes, the
    // performance audit (verify-close, measure-launch-close, audit-startup), and isolated test profiles.
    private static readonly string[] AutomatedFlags =
        ["--selftest", "--ui-smoke", "--performance-audit", "--local-app-data-root", "--report", "--fixture-dir"];

    public static bool ShouldShow(IReadOnlyList<string> args, bool completed)
    {
        bool Has(string flag) => args.Any(argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));
        if (Has(HideFlag)) return false;
        if (Has(ShowFlag)) return true;
        return !completed && !AutomatedFlags.Any(Has);
    }
}
