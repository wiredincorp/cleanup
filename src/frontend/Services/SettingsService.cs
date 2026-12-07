using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cleanup.Services;

public enum AppTheme
{
    Dark,
    Light,
    System,
}

public enum BackdropKind
{
    Acrylic,
    Mica,
    Solid,
}

public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.Dark;

    public BackdropKind Backdrop { get; set; } = BackdropKind.Acrylic;

    /// <summary>"system" preserves native defaults; other presets enable a custom acrylic tint.</summary>
    public string AcrylicTintPreset { get; set; } = "system";
    public string AcrylicTintColor { get; set; } = "#36264D";
    public double AcrylicTintStrength { get; set; } = 65;
    public double AcrylicBackgroundVisibility { get; set; } = 40;

    /// <summary>Shows history diagnostics. Never changes confirmations or privileges.</summary>
    public bool AdvancedMode { get; set; }

    /// <summary>When true, the next launch asks Windows to start cleanup as administrator.</summary>
    public bool RunAsAdministrator { get; set; }

    /// <summary>Set once the welcome tour is finished or skipped, so it opens only on the first launch.</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>When false, the Windows accent color is used and followed live.</summary>
    public bool UseCustomAccent { get; set; }

    /// <summary>Custom accent as #RRGGBB.</summary>
    public string CustomAccent { get; set; } = "#3B82F6";

    /// <summary>Folder last previewed on the Organize page.</summary>
    public string? LastOrganizeFolder { get; set; }

    /// <summary>Organize mode: "simple", "type", "extension", or "date".</summary>
    public string OrganizeMode { get; set; } = "simple";

    /// <summary>Date subfolders: "none", "year", "month", or "yearMonth".</summary>
    public string OrganizeDateFolders { get; set; } = "none";

    /// <summary>When a file name is already taken: "ask", "keepBoth", or "skip".</summary>
    public string OrganizeCollisions { get; set; } = "ask";

    /// <summary>Date folders for Photos and Videos.</summary>
    public string MediaDateFolders { get; set; } = "yearMonth";
    public bool MediaIncludeSubfolders { get; set; } = true;
    public bool MediaSubfoldersDefaultApplied { get; set; }
    public bool PhotosIncludeVideos { get; set; }
    public bool VideosIncludePhotos { get; set; }
    public bool MediaScreenshotsFolder { get; set; }
    public bool MediaRenameByDate { get; set; }
    public bool MediaFindDuplicates { get; set; }

    /// <summary>Photos and Videos layout: "compact" (dense squares), "cards", or "list".</summary>
    public string MediaGalleryLayout { get; set; } = "cards";

    /// <summary>Target edge of a compact tile in pixels; Ctrl+wheel changes it.</summary>
    public int MediaTileSize { get; set; } = 112;

    /// <summary>The Organize tab shown last: organize (files), photos or videos.</summary>
    public string OrganizeTab { get; set; } = "organize";

    /// <summary>The sidebar shows only icons.</summary>
    public bool SidebarCollapsed { get; set; }

    /// <summary>Looks for a newer release once, shortly after launch, and shows an Update button when there is one.</summary>
    public bool CheckForUpdatesAutomatically { get; set; } = true;

    /// <summary>
    /// Folders searched for emulators and their game files. Launcher libraries are found independently.
    /// </summary>
    public List<string> GameFolders { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

/// <summary>Loads and saves user preferences in the app's LocalState folder.</summary>
public static class SettingsService
{
    private static readonly string FilePath = Path.Combine(AppEnvironment.LocalStateDirectory, "settings.json");

    public static AppSettings Current { get; } = Load();

    /// <summary>Raised on the UI thread after any setting changes.</summary>
    public static event Action? Changed;

    public static void Update(Action<AppSettings> change)
    {
        Remember(change);
        Changed?.Invoke();
    }

    /// <summary>Saves a non-visual preference without re-applying the appearance.</summary>
    public static void Remember(Action<AppSettings> change)
    {
        change(Current);
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Preferences are best-effort; the change still applies for this session.
        }
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
                if (!loaded.MediaSubfoldersDefaultApplied)
                {
                    loaded.MediaIncludeSubfolders = true;
                    loaded.MediaSubfoldersDefaultApplied = true;
                }
                return loaded;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new AppSettings { MediaSubfoldersDefaultApplied = true };
    }
}
