using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;

namespace Cleanup.Services;

/// <summary>
/// Checks for, downloads and installs a newer release, the way editors such as T3 Code do: the download happens
/// in the background, is checked against the release's published SHA-256, and installs on the next restart.
/// Store, dev and test copies only point at the release page.
/// </summary>
internal static class Updater
{
    public enum Stage { Idle, Checking, UpToDate, Available, Downloading, Ready, Failed }

    /// <summary>Where updating stands. <see cref="Progress"/> runs from 0 to 1 while downloading.</summary>
    public sealed record Status(Stage Stage, UpdateCheck.Release? Release = null, double Progress = 0, string? Error = null);

    /// <summary>Lets an isolated test copy install updates, so the whole flow can be tested without touching a real profile.</summary>
    public const string AllowInTestCopyFlag = "--allow-self-update";

    private const long MaxDownload = 512L * 1024 * 1024;
    private const int MaxChecksums = 64 * 1024;
    private static readonly object Gate = new();
    private static Task? _work;
    private static string? _download;

    /// <summary>Raised on a background thread whenever <see cref="Current"/> changes.</summary>
    public static event Action<Status>? Changed;

    public static Status Current { get; private set; } = new(Stage.Idle);

    public static ReleaseVersion Version { get; } = ReleaseVersion.FromAssembly(typeof(Updater).Assembly);

    public static UpdateKind Kind
    {
        get
        {
            if (AppEnvironment.IsPackaged) return UpdateKind.None;
            if (AppEnvironment.IsTestCopy && !Environment.GetCommandLineArgs().Any(a => a.Equals(AllowInTestCopyFlag, StringComparison.OrdinalIgnoreCase))) return UpdateKind.None;
            if (AppEnvironment.IsPortableSingleFile) return UpdateKind.Portable;
            // Inno Setup leaves its uninstaller next to the app it installed.
            return File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")) ? UpdateKind.Installer : UpdateKind.None;
        }
    }

    /// <summary>
    /// Checks for a newer release and downloads it. A quiet check (at launch) shows nothing unless it finds an
    /// update; one the person asked for also reports "up to date" and errors. Repeated calls join the running check.
    /// </summary>
    public static Task CheckAsync(bool quiet)
    {
        lock (Gate)
        {
            if (_work is { IsCompleted: false }) return _work;
            if (Current.Stage == Stage.Ready) return Task.CompletedTask;
            _work = Task.Run(() => RunAsync(quiet, AppClosing.Token));
            return _work;
        }
    }

    private static async Task RunAsync(bool quiet, CancellationToken cancel)
    {
        UpdateCheck.Release? release = null;
        try
        {
            if (ReleaseLinks.Repository is not { } repository) throw new InvalidOperationException("This copy of cleanup doesn't know where its releases are published.");
            if (!quiet) Publish(new(Stage.Checking));
            release = await UpdateCheck.FindNewerAsync(repository, Version, cancel);
            if (release is null)
            {
                Publish(new(quiet ? Stage.Idle : Stage.UpToDate));
                return;
            }
            if (UpdateCheck.PickAsset(release, Kind) is not { } asset)
            {
                Publish(new(Stage.Available, release));
                return;
            }
            Publish(new(Stage.Downloading, release));
            string file = await DownloadAsync(release, asset, progress => Publish(new(Stage.Downloading, release, progress)), cancel);
            lock (Gate) _download = file;
            Publish(new(Stage.Ready, release, 1));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Closing.
        }
        catch (Exception error)
        {
            // A quiet check that found a release but couldn't fetch it still offers the release page.
            if (quiet) Publish(release is null ? new(Stage.Idle) : new(Stage.Available, release));
            else Publish(new(Stage.Failed, release, Error: Describe(error)));
        }
    }

    private static void Publish(Status status)
    {
        Current = status;
        Changed?.Invoke(status);
    }

    private static string Describe(Exception error) => error switch
    {
        HttpRequestException or TaskCanceledException => "GitHub couldn't be reached. Check your connection and try again.",
        InvalidDataException => error.Message,
        UnauthorizedAccessException or IOException => $"The update couldn't be saved: {error.Message}",
        _ => error.Message,
    };

    private static async Task<string> DownloadAsync(UpdateCheck.Release release, UpdateCheck.Asset asset, Action<double> progress, CancellationToken cancel)
    {
        UpdateCheck.Asset sums = release.Assets.FirstOrDefault(a => a.Name.Equals(UpdateCheck.ChecksumsAsset, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("This release has no checksum list, so its download can't be verified.");
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"cleanup/{Version}");
        string expected = UpdateCheck.FindChecksum(await GetTextAsync(client, sums.Url, cancel), asset.Name)
            ?? throw new InvalidDataException($"{asset.Name} isn't in the release's checksum list, so it can't be verified.");

        // Tags are already limited to version characters by ReleaseVersion.Parse.
        string folder = Path.Combine(DownloadsFolder, release.Tag);
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, asset.Name);
        if (File.Exists(target) && await HashAsync(target, cancel) == expected)
        {
            progress(1);
            return target;
        }

        string partial = target + ".partial";
        try
        {
            using HttpResponseMessage response = await client.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? asset.Size;
            if (total > MaxDownload) throw new InvalidDataException("The update is larger than expected, so it wasn't downloaded.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (Stream source = await response.Content.ReadAsStreamAsync(cancel))
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                byte[] buffer = new byte[1 << 16];
                long read = 0;
                int shown = -1;
                for (int count; (count = await source.ReadAsync(buffer, cancel)) > 0;)
                {
                    read += count;
                    if (read > MaxDownload) throw new InvalidDataException("The update is larger than expected, so it was discarded.");
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), cancel);
                    int percent = total > 0 ? (int)Math.Min(100, read * 100 / total) : 0;
                    if (percent != shown) progress((shown = percent) / 100.0);
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                throw new InvalidDataException("The download didn't match its published checksum, so it was discarded.");
            File.Move(partial, target, overwrite: true);
            return target;
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Removed with old downloads on a later launch. */ }
        }
    }

    private static async Task<string> GetTextAsync(HttpClient client, Uri url, CancellationToken cancel)
    {
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxChecksums) throw new InvalidDataException("The release's checksum list is unexpectedly large.");
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancel);
        var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        for (int count; (count = await stream.ReadAsync(chunk, cancel)) > 0;)
        {
            if (buffer.Length + count > MaxChecksums) throw new InvalidDataException("The release's checksum list is unexpectedly large.");
            buffer.Write(chunk, 0, count);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancel)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }

    private static string DownloadsFolder => Path.Combine(AppEnvironment.LocalStateDirectory, "updates");

    /// <summary>
    /// Puts the downloaded update in place and returns the program to start once this copy lets go of its
    /// single-instance lock: the new Cleanup.exe, or the new setup, which waits for this process to exit,
    /// installs silently and reopens cleanup.
    /// </summary>
    public static ProcessStartInfo PrepareInstall()
    {
        string file;
        lock (Gate) file = Current.Stage == Stage.Ready && _download is { } ready && File.Exists(ready) ? ready : throw new InvalidOperationException("No update is ready to install.");
        // Test copies only get here with AllowInTestCopyFlag; Kind is None for them otherwise.
        switch (Kind)
        {
            case UpdateKind.Portable:
            {
                string executable = Environment.ProcessPath ?? throw new InvalidOperationException("cleanup couldn't find its own program file.");
                UpdateInstall.ReplaceRunningExecutable(executable, file);
                var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable) };
                // Reopens the same way, which keeps an isolated test copy isolated.
                foreach (string argument in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(argument);
                return start;
            }
            case UpdateKind.Installer:
            {
                var start = new ProcessStartInfo(file) { UseShellExecute = false };
                foreach (string argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/RELAUNCH=1", $"/WAITPID={Environment.ProcessId}" })
                    start.ArgumentList.Add(argument);
                return start;
            }
            default:
                throw new InvalidOperationException("This copy of cleanup can't update itself. Get the new version from the release page.");
        }
    }

    /// <summary>Deletes the copy set aside by the last update and downloads for versions already installed.</summary>
    public static void RemoveLeftoversInBackground() => Task.Run(async () =>
    {
        try
        {
            if (Directory.Exists(DownloadsFolder))
            {
                foreach (string folder in Directory.EnumerateDirectories(DownloadsFolder))
                {
                    if (ReleaseVersion.Parse(Path.GetFileName(folder)) is { } version && version.CompareTo(Version) > 0) continue;
                    try { Directory.Delete(folder, recursive: true); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Retried on the next launch. */ }
                }
            }
            if (Kind != UpdateKind.Portable || Environment.ProcessPath is not { } executable) return;
            // The copy that started this one may take a moment to close.
            for (int attempt = 0; attempt < 10 && !UpdateInstall.RemoveLeftovers(executable); attempt++)
                await Task.Delay(TimeSpan.FromSeconds(1), AppClosing.Token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { /* Retried on the next launch. */ }
    });
}
