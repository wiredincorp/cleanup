using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Cleanup.Services;

internal static class GameInstallMetadata
{
    internal sealed record GogGame(string? Name, string? Version, string? Executable, string? Arguments, string? WorkingDirectory);
    internal sealed record XboxGame(string StoreId, string Identity, string? Version, string Name, string? Publisher,
        string? Executable, string? ApplicationId, string? Logo);

    internal static GogGame? ReadGog(string folder, string id)
    {
        if (!IsGogId(id)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(BoundedMetadata.ReadText(Path.Combine(folder, $"goggame-{id}.info")));
            JsonElement game = document.RootElement;
            if (game.ValueKind != JsonValueKind.Object || ReadId(game, "gameId") != id) return null;
            string? rootId = ReadId(game, "rootGameId");
            if (!string.IsNullOrEmpty(rootId) && rootId != id) return null;
            string? name = Text(game, "name");
            string? version = Text(game, "version");
            if (game.TryGetProperty("playTasks", out JsonElement tasks) && tasks.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement task in tasks.EnumerateArray().Where(IsPlayable).OrderByDescending(IsPrimary))
                {
                    string? directory = InstalledDirectory(folder, Text(task, "workingDir"));
                    string? path = Text(task, "path");
                    string? executable = InstalledFile(folder, path);
                    if (executable is null && directory is not null) executable = InstalledFile(directory, path);
                    if (executable is null || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    return new GogGame(name, version, executable, Text(task, "arguments"), directory ?? Path.GetDirectoryName(executable));
                }
            }
            return new GogGame(name, version, null, null, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static bool IsGogId(string value) => value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);

    private static bool IsPlayable(JsonElement task) => task.ValueKind == JsonValueKind.Object
        && Text(task, "type") is ("FileTask" or "File")
        && (IsPrimary(task) || Text(task, "category") == "game");

    private static bool IsPrimary(JsonElement task) =>
        task.TryGetProperty("isPrimary", out JsonElement value) && value.ValueKind == JsonValueKind.True;

    internal static string? ReadXboxRoot(string driveRoot)
    {
        try
        {
            byte[] marker = BoundedMetadata.ReadBytes(Path.Combine(driveRoot, ".GamingRoot"), 4096);
            if (marker.Length < 12 || (marker.Length & 1) != 0
                || !marker.AsSpan(0, 4).SequenceEqual("RGBX"u8) || BinaryPrimitives.ReadUInt32LittleEndian(marker.AsSpan(4)) != 1)
                return null;
            string relative = Encoding.Unicode.GetString(marker, 8, marker.Length - 8).TrimEnd('\0');
            if (relative is "" or "." || relative.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return InstalledDirectory(driveRoot, relative.TrimStart('\\', '/'));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static XboxGame? ReadXbox(string folder)
    {
        XElement? game = ReadXml(Path.Combine(folder, "MicrosoftGame.config"));
        if (game?.Name.LocalName != "Game") return null;
        string? storeId = Child(game, "StoreId")?.Value.Trim();
        if (storeId is not { Length: 12 } || !storeId.All(char.IsAsciiLetterOrDigit)) return null;
        XElement? identity = Child(game, "Identity");
        string? packageName = (string?)identity?.Attribute("Name");
        if (packageName is null || !IsApplicationId(packageName)) return null;

        XElement? visuals = Child(game, "ShellVisuals");
        XElement? runnable = Child(game, "ExecutableList")?.Elements().FirstOrDefault(element =>
            element.Name.LocalName == "Executable"
            && ((string?)element.Attribute("TargetDeviceFamily") is null or "PC")
            && !string.Equals((string?)element.Attribute("IsDevOnly"), "true", StringComparison.OrdinalIgnoreCase)
            && ((string?)element.Attribute("Name"))?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true);
        if (runnable is null) return null;

        string? executable = InstalledFile(folder, (string?)runnable.Attribute("Name"));
        string? appId = (string?)runnable.Attribute("Id");
        XElement? manifest = ReadXml(Path.Combine(folder, "AppxManifest.xml"));
        if (string.Equals((string?)Child(manifest, "Identity")?.Attribute("Name"), packageName, StringComparison.OrdinalIgnoreCase))
        {
            XElement[] apps = Child(manifest, "Applications")?.Elements().Where(element => element.Name.LocalName == "Application").ToArray() ?? [];
            appId = (string?)apps.FirstOrDefault(element => string.Equals((string?)element.Attribute("Id"), appId, StringComparison.OrdinalIgnoreCase))?.Attribute("Id")
                ?? (apps.Length == 1 ? (string?)apps[0].Attribute("Id") : null);
        }

        string? logo = null;
        foreach (string key in new[] { "Square44x44Logo", "Square150x150Logo", "StoreLogo" })
        {
            logo = ContainedPath(folder, (string?)visuals?.Attribute(key));
            if (logo is not null && Path.GetExtension(logo).Equals(".png", StringComparison.OrdinalIgnoreCase)) break;
            logo = null;
        }
        string? name = (string?)visuals?.Attribute("DefaultDisplayName");
        return new XboxGame(storeId.ToUpperInvariant(), packageName, (string?)identity?.Attribute("Version"),
            string.IsNullOrWhiteSpace(name) || name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? packageName : name,
            (string?)visuals?.Attribute("PublisherDisplayName"), executable, IsApplicationId(appId) ? appId : null, logo);
    }

    private static bool IsApplicationId(string? id) =>
        id is { Length: > 0 and <= 100 } && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');

    private static XElement? ReadXml(string path)
    {
        try
        {
            // XmlReader detects the encoding from disk and rejects external entities and DTDs.
            using var data = new MemoryStream(BoundedMetadata.ReadBytes(path));
            using XmlReader reader = XmlReader.Create(data, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader).Root;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    private static XElement? Child(XElement? owner, string name) =>
        owner?.Elements().FirstOrDefault(element => element.Name.LocalName == name);

    private static string? Text(JsonElement value, string key) =>
        value.TryGetProperty(key, out JsonElement field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? ReadId(JsonElement value, string key) =>
        value.TryGetProperty(key, out JsonElement field) && field.ValueKind == JsonValueKind.Number ? field.GetRawText() : Text(value, key);

    internal static string? InstalledFile(string root, string? relative) =>
        ContainedPath(root, relative) is { } path && File.Exists(path) ? path : null;

    private static string? InstalledDirectory(string root, string? relative) =>
        ContainedPath(root, relative) is { } path && Directory.Exists(path) ? path : null;

    private static string? ContainedPath(string root, string? relative)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(relative)
            || Path.IsPathRooted(relative) || relative.Contains(':') || relative.Contains('\0')) return null;
        try
        {
            string fullRoot = Path.GetFullPath(root);
            string prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(relative, prefix);
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        catch (ArgumentException) { return null; }
    }
}
