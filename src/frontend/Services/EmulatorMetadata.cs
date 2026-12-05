using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Cleanup.Services;

/// <summary>Identifies discs without launching an emulator or loading the entire image.</summary>
internal static class EmulatorMetadata
{
    internal sealed record Disc(string Emulator, string Platform, string Id, string? Title, string? Region);
    internal sealed record Title(string Name, string? Region);

    private static readonly Regex Boot = new(@"(?im)^\s*(BOOT2?)\s*=\s*cdrom0?:[\\/]*([A-Z]{4})[_-]([0-9]{3})\.([0-9]{2})(?:;1)?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Serial = new(@"^[A-Z]{4}-[0-9]{5}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex FileSerial = new(@"(?:^|[\s\[(])([A-Z]{4})[-_]([0-9]{3})\.?([0-9]{2})(?:$|[\s\])])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex CueFile = new("^FILE\\s+\"([^\"]+)\"\\s+BINARY$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CueTime = new(@"^INDEX\s+01\s+(\d{1,4}):(\d{2}):(\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] CoverExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    internal static bool Supports(string emulator) => emulator is "Dolphin" or "PCSX2" or "DuckStation";

    internal static Disc? ReadDisc(string path)
    {
        try
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".cue") return ReadCue(path);
            if (extension is not (".iso" or ".gcm" or ".wbfs" or ".rvz" or ".wia")) return null;
            using FileStream stream = Open(path);
            Span<byte> header = stackalloc byte[128];
            if (!ReadAt(stream, 0, header)) return null;
            if (extension is ".rvz" or ".wia")
            {
                ReadOnlySpan<byte> magic = extension == ".rvz" ? "RVZ\x01"u8 : "WIA\x01"u8;
                if (!header[..4].SequenceEqual(magic) || BinaryPrimitives.ReadUInt32BigEndian(header[12..]) < 144
                    || !ReadAt(stream, 0x58, header)) return null;
            }
            else if (extension == ".wbfs")
            {
                // A standalone WBFS image stores its first disc at the next host sector.
                if (!header[..4].SequenceEqual("WBFS"u8) || header[8] is < 9 or > 16
                    || header[12] == 0 || !ReadAt(stream, 1L << header[8], header)) return null;
            }

            Disc? dolphin = ReadDolphin(header);
            return dolphin ?? (extension == ".iso" ? ReadPlayStation(stream, 0, 2048, 0) : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static Disc? ReadDolphin(ReadOnlySpan<byte> header)
    {
        bool wii = BinaryPrimitives.ReadUInt32BigEndian(header[0x18..]) == 0x5d1c9ea3;
        if (!wii && BinaryPrimitives.ReadUInt32BigEndian(header[0x1c..]) != 0xc2339f3d) return null;
        string id = Encoding.ASCII.GetString(header[..6]);
        if (!id.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character))) return null;
        ReadOnlySpan<byte> title = header[0x20..0x60];
        int terminator = title.IndexOf((byte)0);
        if (terminator >= 0) title = title[..terminator];
        Encoding encoding = id[3] == 'J' ? CodePagesEncodingProvider.Instance.GetEncoding(932) ?? Encoding.Latin1 : Encoding.Latin1;
        string name = encoding.GetString(title).Trim();
        string? region = id[3] switch
        {
            'E' => "North America", 'J' => "Japan", 'K' or 'Q' or 'T' => "Korea",
            'W' => "Taiwan", 'C' => "China", 'A' => "World", 'U' => "Australia",
            'D' or 'F' or 'H' or 'I' or 'L' or 'M' or 'P' or 'R' or 'S' or 'X' or 'Y' or 'Z' => "Europe",
            _ => null,
        };
        return new Disc("Dolphin", wii ? "Wii" : "GameCube", id,
            name.Length > 0 && !name.Any(char.IsControl) ? name : null, region);
    }

    private static Disc? ReadCue(string path)
    {
        string? image = null;
        int sector = 0;
        int payload = 0;
        foreach (string raw in Encoding.UTF8.GetString(BoundedMetadata.ReadBytes(path, 64 * 1024)).TrimStart('\uFEFF').Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("FILE ", StringComparison.OrdinalIgnoreCase))
            {
                Match match = CueFile.Match(line);
                string name = match.Success ? match.Groups[1].Value : "";
                image = name.Length > 0 && name == Path.GetFileName(name) && !Path.IsPathRooted(name)
                    ? Path.Combine(Path.GetDirectoryName(path)!, name) : null;
                sector = 0;
            }
            else if (line.StartsWith("TRACK ", StringComparison.OrdinalIgnoreCase))
            {
                (sector, payload) = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Last().ToUpperInvariant() switch
                {
                    "MODE1/2048" => (2048, 0), "MODE1/2352" => (2352, 16),
                    "MODE2/2352" => (2352, 24), "MODE2/2336" => (2336, 8),
                    _ => (0, 0),
                };
            }
            else if (image is not null && sector > 0 && CueTime.Match(line) is { Success: true } time)
            {
                int seconds = int.Parse(time.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                int frames = int.Parse(time.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (seconds >= 60 || frames >= 75) return null;
                long first = (int.Parse(time.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 60L + seconds) * 75 + frames;
                using FileStream stream = Open(image);
                return ReadPlayStation(stream, first, sector, payload);
            }
        }
        return null;
    }

    private static Disc? ReadPlayStation(FileStream stream, long first, int sector, int payload)
    {
        Span<byte> page = stackalloc byte[2048];
        if (!ReadAt(stream, (first + 16) * sector + payload, page) || !page[..7].SequenceEqual("\u0001CD001\u0001"u8))
            return null;

        uint root = BinaryPrimitives.ReadUInt32LittleEndian(page[158..]);
        uint directorySize = BinaryPrimitives.ReadUInt32LittleEndian(page[166..]);
        if (root < 16 || directorySize is 0 or > 64 * 1024) return null;
        for (int pageOffset = 0; pageOffset < directorySize; pageOffset += page.Length)
        {
            if (!ReadAt(stream, (first + root + pageOffset / page.Length) * sector + payload, page))
                return null;
            int valid = (int)Math.Min(page.Length, directorySize - pageOffset);
            for (int at = 0; at < valid && page[at] != 0; at += page[at])
            {
                int recordSize = page[at];
                if (recordSize < 34 || recordSize > valid - at || page[at + 32] > recordSize - 33) return null;
                if (!page.Slice(at + 33, page[at + 32]).SequenceEqual("SYSTEM.CNF;1"u8)) continue;
                uint location = BinaryPrimitives.ReadUInt32LittleEndian(page[(at + 2)..]);
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(page[(at + 10)..]);
                if (location < 16 || length is 0 or > 2048 || (page[at + 25] & 2) != 0
                    || !ReadAt(stream, (first + location) * sector + payload, page[..(int)length])) return null;
                Match match = Boot.Match(Encoding.ASCII.GetString(page[..(int)length]));
                if (!match.Success) return null;
                string id = $"{match.Groups[2].Value}-{match.Groups[3].Value}{match.Groups[4].Value}".ToUpperInvariant();
                bool ps2 = match.Groups[1].Value.Equals("BOOT2", StringComparison.OrdinalIgnoreCase);
                return new Disc(ps2 ? "PCSX2" : "DuckStation", ps2 ? "PlayStation 2" : "PlayStation", id, null, PlayStationRegion(id));
            }
        }
        return null;
    }

    private static string? PlayStationRegion(string id) => id[..4] switch
    {
        "SCUS" or "SLUS" => "North America",
        "SCES" or "SLES" or "SCED" or "SLED" => "Europe",
        "SCPS" or "SLPS" or "SLPM" or "SCPM" => "Japan",
        "SCKA" or "SLKA" => "Korea",
        "SCAJ" or "SLAJ" or "SCZS" => "Asia",
        _ => null,
    };

    internal static string? SerialInFileName(string file, IReadOnlyDictionary<string, Title> catalog)
    {
        Match serial = FileSerial.Match(Path.GetFileNameWithoutExtension(file));
        if (!serial.Success) return null;
        string id = $"{serial.Groups[1].Value}-{serial.Groups[2].Value}{serial.Groups[3].Value}".ToUpperInvariant();
        return catalog.ContainsKey(id) ? id : null;
    }

    internal static Dictionary<string, Title> ReadCatalog(string path, CancellationToken cancel)
    {
        var titles = new Dictionary<string, Title>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Read only the scalar fields in the official catalogs. Other YAML fields are emulator settings.
            using var content = new StringReader(Encoding.UTF8.GetString(BoundedMetadata.ReadBytes(path, 16 * 1024 * 1024)).TrimStart('\uFEFF'));
            string? id = null, name = null, region = null;
            int propertyIndent = 0;
            void Commit()
            {
                if (id is not null && !string.IsNullOrWhiteSpace(name))
                    titles.TryAdd(id, new Title(name, region ?? PlayStationRegion(id)));
            }
            while (content.ReadLine() is { } line)
            {
                cancel.ThrowIfCancellationRequested();
                string property = line.TrimStart();
                if (property.Length == 0 || property.StartsWith('#')) continue;
                int indent = line.Length - property.Length;
                if (indent == 0)
                {
                    Commit();
                    string key = property.EndsWith(':') ? Scalar(property[..^1]) : "";
                    id = Serial.IsMatch(key) ? key : null;
                    name = region = null;
                    propertyIndent = 0;
                    continue;
                }
                if (id is null) continue;
                if (propertyIndent == 0) propertyIndent = indent;
                if (indent != propertyIndent) continue;
                if (property.StartsWith("name:", StringComparison.Ordinal)) name = Scalar(property[5..]);
                if (property.StartsWith("region:", StringComparison.Ordinal)) region = Scalar(property[7..]);
            }
            Commit();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return titles;
    }

    private static string Scalar(string value)
    {
        value = value.Trim();
        if (value.Length < 2) return value;
        if (value[0] == '"' && value[^1] == '"')
        {
            try { return System.Text.Json.JsonSerializer.Deserialize<string>(value) ?? ""; }
            catch (System.Text.Json.JsonException) { return value[1..^1]; }
        }
        if (value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        int comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment < 0 ? value : value[..comment].TrimEnd();
    }

    internal static string? FindCover(IEnumerable<string> folders, params string?[] names)
    {
        foreach (string? title in names)
        {
            if (string.IsNullOrWhiteSpace(title)) continue;
            string name = string.Concat(title.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).TrimEnd('.', ' ');
            if (name.Length is 0 or > 240 || name is "." or "..") continue;
            foreach (string folder in folders)
            {
                foreach (string extension in CoverExtensions)
                {
                    string file = Path.Combine(folder, name + extension);
                    if (File.Exists(file)) return file;
                }
            }
        }
        return null;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);

    private static bool ReadAt(FileStream stream, long offset, Span<byte> data)
    {
        if (offset < 0 || offset > stream.Length - data.Length) return false;
        stream.Position = offset;
        stream.ReadExactly(data);
        return true;
    }
}
