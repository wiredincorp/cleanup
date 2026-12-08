using System.IO.Enumeration;

namespace Cleanup.Services;

/// <summary>
/// Fast, read-only scanner that discovers all photos and videos across a folder
/// (and optionally its subfolders) for visual gallery browsing and playback.
/// Unlike the organizer planner, this includes already-organized date/Screenshots
/// folders so users can view and play their entire library.
/// </summary>
internal static class MediaLibraryScanner
{
    public const int MaxDepth = 8;
    /// <summary>Most photos and videos one gallery lists; matches the sort limit.</summary>
    public const int MaxItems = 20_000;
    /// <summary>
    /// Bounds the walk itself. Other files don't count toward <see cref="MaxItems"/>,
    /// so a Downloads folder full of documents and archives still lists all its media.
    /// </summary>
    public const int MaxVisited = 1_000_000;

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jfif", "jxl", "png", "gif", "bmp", "webp", "heic", "heif",
        "tif", "tiff", "raw", "cr2", "nef", "arw", "dng", "avif", "cr3",
        "orf", "rw2", "raf", "pef", "srw", "nrw",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "mov", "avi", "wmv", "webm", "m4v", "flv", "mpg", "mpeg",
        "3gp", "3g2", "mts", "m2ts", "m2t", "ts", "ogv", "vob", "asf",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> PhotoLookup =
        PhotoExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> VideoLookup =
        VideoExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    private const FileAttributes CloudRecallFlags =
        FileAttributes.Offline | (FileAttributes)0x00400000 | (FileAttributes)0x00040000;

    public sealed record MediaFileEntry(
        string FullPath,
        string FileName,
        string RelativeFolder,
        string Extension,
        ulong SizeBytes,
        DateTime ModifiedLocal,
        bool IsVideo);

    public sealed record FolderSummary(string RelativePath, string DisplayName, int FileCount);

    public sealed class ScanSnapshot
    {
        public required string RootPath { get; init; }
        public required MediaFileEntry[] Items { get; init; }
        public required FolderSummary[] Folders { get; init; }
        public int DirectSubfolderCount { get; init; }
        public bool Truncated { get; init; }
    }

    public static bool IsPhotoExtension(string extension) =>
        PhotoExtensions.Contains(extension.TrimStart('.'));

    public static bool IsVideoExtension(string extension) =>
        VideoExtensions.Contains(extension.TrimStart('.'));

    public static bool MatchesMediaFilter(string extension, string mediaFilter, out bool isVideo)
    {
        string ext = extension.TrimStart('.');
        bool video = VideoExtensions.Contains(ext);
        bool photo = !video && PhotoExtensions.Contains(ext);
        isVideo = video;
        return mediaFilter switch
        {
            "videos" => video,
            "photosAndVideos" => photo || video,
            _ => photo,
        };
    }

    private enum EntryKind { Folder, Media }

    private readonly record struct ScanEntry(EntryKind Kind, string FullPath, string Name, ulong Size, DateTime ModifiedLocal, bool IsVideo);

    /// <summary>Matches a file name by extension without allocating.</summary>
    private static bool MatchesFileName(ReadOnlySpan<char> fileName, string mediaFilter, out bool isVideo)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(fileName).TrimStart('.');
        bool video = VideoLookup.Contains(ext);
        bool photo = !video && PhotoLookup.Contains(ext);
        isVideo = video;
        return mediaFilter switch
        {
            "videos" => video,
            "photosAndVideos" => photo || video,
            _ => photo,
        };
    }

    public static ScanSnapshot Scan(string rootPath, string mediaFilter, bool includeSubfolders, CancellationToken cancel)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var items = new List<MediaFileEntry>();
        var folderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int directSubfolders = 0;
        int visitedEntries = 0;
        bool truncated = false;
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
            RecurseSubdirectories = false,
        };

        var pending = new Queue<(string Dir, string Relative, int Depth)>();
        pending.Enqueue((fullRoot, "", 0));

        while (pending.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var (dir, relative, depth) = pending.Dequeue();

            // Entries are filtered on the raw directory record, so the many
            // non-media files in a folder like Downloads cost no allocations.
            IEnumerable<ScanEntry> entries;
            try
            {
                entries = new FileSystemEnumerable<ScanEntry>(dir,
                    (ref FileSystemEntry entry) =>
                    {
                        if (entry.IsDirectory)
                            return new ScanEntry(EntryKind.Folder, entry.ToFullPath(), entry.FileName.ToString(), 0, default, false);
                        MatchesFileName(entry.FileName, mediaFilter, out bool isVideo);
                        return new ScanEntry(EntryKind.Media, entry.ToFullPath(), entry.FileName.ToString(),
                            (ulong)Math.Max(0, entry.Length), entry.LastWriteTimeUtc.LocalDateTime, isVideo);
                    }, options)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        visitedEntries++;
                        if (entry.IsDirectory) return true;
                        if ((entry.Attributes & CloudRecallFlags) != 0) return false;
                        return MatchesFileName(entry.FileName, mediaFilter, out _);
                    },
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            try
            {
                foreach (ScanEntry entry in entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (visitedEntries > MaxVisited || items.Count >= MaxItems)
                    {
                        truncated = true;
                        break;
                    }

                    if (entry.Kind == EntryKind.Folder)
                    {
                        if (FolderScan.IsProtectedSystem(entry.FullPath))
                            continue;
                        if (depth == 0)
                            directSubfolders++;
                        if (includeSubfolders && depth < MaxDepth)
                        {
                            string childRelative = string.IsNullOrEmpty(relative)
                                ? entry.Name
                                : Path.Combine(relative, entry.Name);
                            pending.Enqueue((entry.FullPath, childRelative, depth + 1));
                        }
                        continue;
                    }

                    items.Add(new MediaFileEntry(
                        entry.FullPath,
                        entry.Name,
                        relative,
                        Path.GetExtension(entry.Name).TrimStart('.').ToUpperInvariant(),
                        entry.Size,
                        entry.ModifiedLocal,
                        entry.IsVideo));

                    folderCounts[relative] = folderCounts.TryGetValue(relative, out int count) ? count + 1 : 1;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A folder that disappears or locks mid-walk keeps what was already listed.
            }

            if (truncated) break;
        }

        items.Sort((left, right) =>
        {
            int byDate = right.ModifiedLocal.CompareTo(left.ModifiedLocal);
            return byDate != 0 ? byDate : StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
        });

        FolderSummary[] folders = folderCounts
            .OrderBy(pair => pair.Key.Length > 0 ? 1 : 0)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new FolderSummary(
                pair.Key,
                string.IsNullOrEmpty(pair.Key) ? "Root folder" : pair.Key,
                pair.Value))
            .ToArray();

        return new ScanSnapshot
        {
            RootPath = fullRoot,
            Items = items.ToArray(),
            Folders = folders,
            DirectSubfolderCount = directSubfolders,
            Truncated = truncated,
        };
    }
}
