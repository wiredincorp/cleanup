namespace Cleanup.Services;

/// <summary>
/// Set when the app starts to close. Windows still runs queued UI work while it tears the
/// window down, and touching a control then ends the process with a stowed exception
/// (0xC000027B). Background work stops on <see cref="Token"/>, and anything that resumes on
/// the UI thread checks <see cref="Started"/> before it touches a control.
/// </summary>
internal static class AppClosing
{
    private static readonly CancellationTokenSource Source = new();

    public static CancellationToken Token { get; } = Source.Token;

    public static bool Started => Source.IsCancellationRequested;

    public static void Begin() => Source.Cancel();
}
