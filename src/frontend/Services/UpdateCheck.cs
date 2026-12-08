using System.Net.Http;
using System.Text.Json;

namespace Cleanup.Services;

/// <summary>How this copy of cleanup can replace itself with a newer release.</summary>
internal enum UpdateKind
{
    /// <summary>Store, dev or test copies: the release page is offered instead.</summary>
    None,
    /// <summary>The single downloadable Cleanup.exe, swapped in place.</summary>
    Portable,
    /// <summary>A copy installed by the setup program, updated by running the new setup silently.</summary>
    Installer,
}

/// <summary>
/// Finds a newer desktop release on GitHub: once shortly after launch (unless turned off in
/// Settings) and whenever the person asks. These are the app's only background network requests.
/// </summary>
internal static class UpdateCheck
{
    public sealed record Asset(string Name, Uri Url, long Size);

    public sealed record Release(ReleaseVersion Version, string Tag, Uri Page, IReadOnlyList<Asset> Assets);

    /// <summary>The checksum list published with every release since 0.1.4.</summary>
    public const string ChecksumsAsset = "SHA256SUMS.txt";

    /// <summary>The newest published release newer than <paramref name="current"/>, or null when up to date.</summary>
    public static async Task<Release?> FindNewerAsync(Uri repository, ReleaseVersion current, CancellationToken cancellation = default)
    {
        string[] path = repository.AbsolutePath.Trim('/').Split('/');
        if (repository.Host != "github.com" || path.Length != 2) throw new InvalidOperationException("Releases are not hosted on GitHub.");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"cleanup/{current}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        byte[] body = await client.GetByteArrayAsync(
            $"https://api.github.com/repos/{path[0]}/{path[1]}/releases?per_page=100", cancellation);
        using JsonDocument releases = JsonDocument.Parse(body);
        return SelectNewer(releases.RootElement, repository, current);
    }

    internal static Release? SelectNewer(JsonElement releases, Uri repository, ReleaseVersion current)
    {
        Release? newest = null;
        foreach (JsonElement release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean()) continue;
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            ReleaseVersion? version = ReleaseVersion.Parse(tag);
            if (version is null || (current.Prerelease is null && (version.Prerelease is not null || release.GetProperty("prerelease").GetBoolean()))) continue;
            if (!Uri.TryCreate(release.GetProperty("html_url").GetString(), UriKind.Absolute, out Uri? page) || page.Scheme != "https" || page.Host != "github.com" || !page.AbsolutePath.StartsWith(repository.AbsolutePath.TrimEnd('/') + "/releases/", StringComparison.OrdinalIgnoreCase)) continue;
            if (newest is null || version.CompareTo(newest.Version) > 0) newest = new Release(version, tag, page, ReadAssets(release, repository, tag));
        }
        return newest is not null && newest.Version.CompareTo(current) > 0 ? newest : null;
    }

    // Only files attached to this release of this repository are accepted, so a download can never point elsewhere.
    private static Asset[] ReadAssets(JsonElement release, Uri repository, string tag)
    {
        if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array) return [];
        string prefix = repository.AbsolutePath.TrimEnd('/') + "/releases/download/" + Uri.EscapeDataString(tag) + "/";
        var found = new List<Asset>();
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
            if (name.Length == 0 || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.StartsWith('.')) continue;
            if (!asset.TryGetProperty("browser_download_url", out JsonElement u) || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out Uri? url)) continue;
            if (url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" || !url.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            long size = asset.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long value) ? value : 0;
            found.Add(new Asset(name, url, size));
        }
        return [.. found];
    }

    /// <summary>The file this kind of copy installs from: Cleanup.exe, or the x64 setup program.</summary>
    internal static Asset? PickAsset(Release release, UpdateKind kind) => kind switch
    {
        UpdateKind.Portable => release.Assets.FirstOrDefault(a => a.Name.Equals("Cleanup.exe", StringComparison.OrdinalIgnoreCase)),
        UpdateKind.Installer => release.Assets.FirstOrDefault(a => a.Name.EndsWith("-windows-x64-setup.exe", StringComparison.OrdinalIgnoreCase)),
        _ => null,
    };

    /// <summary>The lowercase SHA-256 listed for <paramref name="fileName"/> in a SHA256SUMS file, or null.</summary>
    internal static string? FindChecksum(string checksums, string fileName)
    {
        foreach (string raw in checksums.TrimStart('﻿').Split('\n'))
        {
            string line = raw.Trim();
            int space = line.IndexOf(' ');
            if (space != 64) continue;
            string hash = line[..64], name = line[space..].Trim().TrimStart('*');
            if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase) && hash.All(char.IsAsciiHexDigit)) return hash.ToLowerInvariant();
        }
        return null;
    }
}
