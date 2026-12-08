using Cleanup.Interop;
using Microsoft.Win32;

namespace Cleanup.Services;

internal static partial class GameLibrary
{
    private const string GogGamesKey = @"SOFTWARE\GOG.com\Games";
    private sealed record GogRegistration(string Id, string Folder, string? Name, string? Version, string? Executable, string? Arguments);

    private static IEnumerable<GameEntry> ScanGog(IReadOnlyList<AppRecord> installed, CancellationToken cancellation)
    {
        var byLocation = installed.Where(IsGogApp).ToLookup(app => LocalFolder(app.InstallLocation), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                foreach (GogRegistration registration in GogRegistrations(hive, view))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (seen.Contains(registration.Id)) continue;
                    if (ReadGogGame(registration, byLocation[registration.Folder]) is { } game)
                    {
                        seen.Add(registration.Id);
                        yield return game;
                    }
                }
            }
        }

        // Offline installers also leave this manifest in their registered install folder.
        foreach (string folder in byLocation.Select(group => group.Key).OfType<string>())
        {
            foreach (string file in ListEntries(folder, "goggame-*.info", directories: false))
            {
                cancellation.ThrowIfCancellationRequested();
                string id = Path.GetFileNameWithoutExtension(file)[8..];
                if (seen.Contains(id)) continue;
                if (ReadGogGame(new GogRegistration(id, folder, null, null, null, null), byLocation[folder]) is { } game)
                {
                    seen.Add(id);
                    yield return game;
                }
            }
        }
    }

    private static List<GogRegistration> GogRegistrations(RegistryHive hive, RegistryView view)
    {
        var entries = new List<GogRegistration>();
        try
        {
            using RegistryKey registry = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? games = registry.OpenSubKey(GogGamesKey);
            if (games is null) return entries;
            foreach (string id in games.GetSubKeyNames().Take(MaxEntries))
            {
                if (!GameInstallMetadata.IsGogId(id)) continue;
                using RegistryKey? game = games.OpenSubKey(id);
                if (game is null || LocalFolder(game.GetValue("path") as string) is not { } folder) continue;
                entries.Add(new GogRegistration(id, folder, game.GetValue("gameName") as string,
                    game.GetValue("ver") as string, game.GetValue("exe") as string, game.GetValue("launchParam") as string));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return entries;
    }

    private static GameEntry? ReadGogGame(GogRegistration registration, IEnumerable<AppRecord> installed)
    {
        string folder = registration.Folder;
        GameInstallMetadata.GogGame? manifest = GameInstallMetadata.ReadGog(folder, registration.Id);
        string? name = manifest?.Name ?? registration.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        AppRecord? source = installed.FirstOrDefault(app => app.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(app.RegistryKey)?.Equals(registration.Id + "_is1", StringComparison.OrdinalIgnoreCase) == true);

        string? executable = manifest?.Executable;
        string? arguments = manifest?.Arguments;
        if (executable is null && registration.Executable is { Length: > 0 } registered)
        {
            registered = registered.Trim().Trim('"');
            string relative = Path.IsPathFullyQualified(registered) ? Path.GetRelativePath(folder, registered) : registered;
            executable = GameInstallMetadata.InstalledFile(folder, relative);
            arguments = registration.Arguments;
        }
        if (executable is null || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;

        return new GameEntry(new AppRecord
        {
            Id = "gog:" + registration.Id,
            DisplayName = name,
            Publisher = "GOG",
            Technology = "gog",
            Scope = source?.Scope ?? "currentUser",
            InstallLocation = folder,
            InstallDate = source?.InstallDate,
            InstallSource = manifest?.Executable is not null ? "GOG game manifest" : "GOG Windows registration",
            Version = manifest?.Version ?? source?.Version ?? registration.Version,
            EstimatedSizeBytes = source?.EstimatedSizeBytes,
            IconSource = executable,
            GameExecutable = executable,
            ArtworkStem = Path.Combine(folder, $"goggame-{registration.Id}"),
            GameIdentifier = registration.Id,
            InventoryId = source?.Id,
            Uninstall = new UninstallMethodInfo { Kind = "notAvailable", Reason = "Uninstall this game in GOG GALAXY or Windows Installed apps." },
        }, new LaunchTarget(LaunchKind.Program, executable, arguments, manifest?.WorkingDirectory ?? Path.GetDirectoryName(executable)));
    }

    private static bool IsGogApp(AppRecord app) => app.Publisher?.Trim() is { } publisher
        && (publisher.Equals("GOG.com", StringComparison.OrdinalIgnoreCase) || publisher.Equals("GOG", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<GameEntry> ScanXbox(IReadOnlyList<AppRecord> installed, CancellationToken cancellation)
    {
        var packages = installed.Where(app => app.Technology == "msix" && app.PackageFamilyName?.LastIndexOf('_') > 0)
            .ToLookup(app => app.PackageFamilyName![..app.PackageFamilyName!.LastIndexOf('_')], StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            cancellation.ThrowIfCancellationRequested();
            if (drive.DriveType != DriveType.Fixed || GameInstallMetadata.ReadXboxRoot(drive.Name) is not { } root) continue;
            foreach (string directory in ListEntries(root, "*", directories: true))
            {
                cancellation.ThrowIfCancellationRequested();
                foreach (string folder in new[] { Path.Combine(directory, "Content"), directory })
                {
                    if (folders.Add(folder) && ReadXboxGame(folder, packages) is { } game && stores.Add(game.Record.Id))
                        yield return game;
                }
            }
        }

        // Some registered games are still stored in the Windows package directory.
        foreach (AppRecord package in packages.SelectMany(group => group))
        {
            cancellation.ThrowIfCancellationRequested();
            if (LocalFolder(package.InstallLocation) is { } folder && folders.Add(folder)
                && ReadXboxGame(folder, packages) is { } game && stores.Add(game.Record.Id)) yield return game;
        }
    }

    private static GameEntry? ReadXboxGame(string folder, ILookup<string, AppRecord> packages)
    {
        // Some launcher packages use the same install layout and GDK schema as games.
        if (GameInstallMetadata.ReadXbox(folder) is not { } data || data.StoreId == "9PGW18NPBZV5") return null;
        AppRecord? package = packages[data.Identity].FirstOrDefault();
        LaunchTarget? launch = (package?.PackageFamilyName, data.ApplicationId) switch
        {
            (string family, string app) => new LaunchTarget(LaunchKind.Uri, $"shell:AppsFolder\\{family}!{app}"),
            _ => null,
        };
        if (launch is null && data.Executable is not null && GameInstallMetadata.InstalledFile(folder, "GameLaunchHelper.exe") is { } helper)
            launch = new LaunchTarget(LaunchKind.Program, helper, null, folder);
        if (launch is null) return null;

        return new GameEntry(new AppRecord
        {
            Id = "xbox:" + data.StoreId,
            DisplayName = package?.DisplayName ?? data.Name,
            Publisher = data.Publisher ?? package?.Publisher ?? "Xbox",
            Technology = "xbox",
            Scope = "currentUser",
            InstallLocation = folder,
            InstallDate = package?.InstallDate,
            InstallSource = "Xbox install manifest",
            Version = package?.Version ?? data.Version,
            PackageFamilyName = package?.PackageFamilyName,
            ArtworkPath = data.Logo,
            IconSource = package?.IconSource,
            FallbackIconSource = data.Executable,
            GameExecutable = data.Executable,
            GameIdentifier = data.StoreId,
            InventoryId = package?.Id,
            Uninstall = new UninstallMethodInfo { Kind = "notAvailable", Reason = "Uninstall this game from the Xbox app or Windows Installed apps." },
        }, launch);
    }

    private static string? LocalFolder(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        string folder = Environment.ExpandEnvironmentVariables(location.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(folder)) return null;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    private static string[] ListEntries(string folder, string pattern, bool directories)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        try
        {
            return (directories ? Directory.EnumerateDirectories(folder, pattern, options) : Directory.EnumerateFiles(folder, pattern, options))
                .Take(MaxEntries).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
