using Cleanup.Interop;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Cleanup.Services;

/// <summary>
/// Loads application icons on request, with a small concurrency limit. It keeps no
/// bitmaps itself: the caller owns each icon and decides how long to keep it.
/// Missing or unreadable icons resolve to null and the UI shows a letter avatar instead.
/// </summary>
internal static class IconLoader
{
    private static readonly SemaphoreSlim Gate = new(4);
    private static readonly string[] ArtExtensions = [".png", ".ico", ".jpg", ".jpeg", ".webp"];

    public static async Task<ImageSource?> LoadAsync(AppRecord app)
    {
        await Gate.WaitAsync();
        try
        {
            if (AppClosing.Started) return null;
            string[] files = await Task.Run(() => Candidates(app)
                .Select(FindExisting)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
            foreach (string file in files)
            {
                if (AppClosing.Started) return null;
                if (await LoadFileAsync(file) is { } icon) return icon;
            }
            return null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Turns a DisplayIcon value ("C:\app.exe,0") or package logo URI into a local file path.</summary>
    internal static string? ResolvePath(AppRecord app) => ResolvePath(app.IconSource);

    private static string? ResolvePath(string? value)
    {
        string? source = value?.Trim();
        if (string.IsNullOrEmpty(source))
        {
            return null;
        }
        if (source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && !uri.IsUnc ? uri.LocalPath : null;
        }

        source = source.Trim('"');
        int comma = source.LastIndexOf(',');
        if (comma > 2 && int.TryParse(source[(comma + 1)..].Trim(), out _))
        {
            source = source[..comma].Trim().Trim('"');
        }
        source = Environment.ExpandEnvironmentVariables(source);
        return IsLocalPath(source) ? source : null;
    }

    private static bool IsLocalPath(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal);

    private static IEnumerable<string> Candidates(AppRecord app)
    {
        if (app.ArtworkPath is { } artwork && IsLocalPath(artwork)) yield return artwork;
        // A comma followed by digits can be part of a game title. Only
        // registered DisplayIcon values have an optional resource index.
        if (app.ArtworkStem is { } stem && IsLocalPath(stem))
        {
            foreach (string extension in ArtExtensions)
            {
                string art = stem + extension;
                if (File.Exists(art)) yield return art;
            }
        }
        if (ResolvePath(app) is { } registered) yield return registered;
        if (ResolvePath(app.FallbackIconSource) is { } fallback) yield return fallback;

        if (ResolvePath(app.InstallLocation) is not { } location) yield break;
        string[] programs = app.DisplayName.Trim() switch
        {
            "Steam" => ["steam.exe"],
            "Epic Games Launcher" => [@"Portal\Binaries\Win64\EpicGamesLauncher.exe", @"Portal\Binaries\Win32\EpicGamesLauncher.exe"],
            "GOG GALAXY" => ["GalaxyClient.exe"],
            "Battle.net" => ["Battle.net Launcher.exe", "Battle.net.exe"],
            "Ubisoft Connect" => ["UbisoftConnect.exe", "upc.exe"],
            "EA app" => ["EADesktop.exe", @"EA Desktop\EADesktop.exe"],
            _ => [],
        };
        foreach (string program in programs)
        {
            string candidate = Path.Combine(location, program);
            if (File.Exists(candidate)) yield return candidate;
        }
    }

    private static async Task<ImageSource?> LoadFileAsync(string path)
    {
        try
        {
            StorageFile storageFile = await StorageFile.GetFileFromPathAsync(path);
            if (AppClosing.Started) return null;
            var bitmap = new BitmapImage { DecodePixelWidth = 64 };
            if (ArtExtensions.Contains(storageFile.FileType, StringComparer.OrdinalIgnoreCase))
            {
                using var stream = await storageFile.OpenReadAsync();
                if (AppClosing.Started || stream.Size is 0 or > 8 * 1024 * 1024) return null;
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }

            using StorageItemThumbnail thumbnail = await storageFile.GetThumbnailAsync(ThumbnailMode.SingleItem, 32, ThumbnailOptions.UseCurrentScale);
            if (thumbnail is null || AppClosing.Started)
            {
                return null;
            }
            await bitmap.SetSourceAsync(thumbnail);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Package logos are often stored only as scale- or size-qualified variants
    /// (Logo.scale-100.png) of the declared name (Logo.png).
    /// </summary>
    private static string? FindExisting(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }
        string? directory = Path.GetDirectoryName(path);
        if (directory is null || !Directory.Exists(directory))
        {
            return null;
        }
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        return Directory.EnumerateFiles(directory, $"{stem}.*{extension}")
            .OrderBy(f => f.Contains("targetsize-32", StringComparison.OrdinalIgnoreCase) ? 0
                : f.Contains("scale-100", StringComparison.OrdinalIgnoreCase) ? 1
                : f.Contains("contrast", StringComparison.OrdinalIgnoreCase) ? 3 : 2)
            .FirstOrDefault();
    }
}
