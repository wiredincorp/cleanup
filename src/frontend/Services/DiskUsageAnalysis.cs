using System.Runtime.InteropServices;

namespace Cleanup.Services;

/// <summary>
/// WizTree-style storage analytics over FolderScan trees: largest files,
/// extension breakdown, category color coding, squarified treemap layout,
/// and safe Recycle Bin deletion.
/// </summary>
internal static class DiskUsageAnalysis
{
    public sealed record FileTypeSummary(
        string Extension,
        string Category,
        int FileCount,
        ulong TotalBytes,
        double Percent,
        uint ColorArgb);

    public sealed record TreemapInput(
        string Label,
        string FullPath,
        ulong SizeBytes,
        bool IsFolder,
        uint ColorArgb,
        FolderScan.Node? Node);

    public sealed record TreemapTile(
        TreemapInput Item,
        double X,
        double Y,
        double Width,
        double Height,
        double Percent);

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".mpg", ".mpeg", ".3gp", ".mts", ".m2ts", ".ts", ".vob" };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".svg", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".psd", ".avif" };
    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus", ".aiff" };
    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".zst", ".iso", ".cab", ".img", ".vhd", ".vhdx", ".wim", ".esd", ".pak", ".vpk" };
    private static readonly HashSet<string> DocumentExts = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv", ".json", ".xml", ".log", ".epub" };
    private static readonly HashSet<string> ExecutableExts = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".msi", ".msix", ".appx", ".sys", ".bin", ".so", ".pdb", ".lib" };

    public static (string Category, uint ColorArgb) Classify(string name, bool isFolder)
    {
        if (isFolder) return ("Folder", 0xFF3B82F6);
        string ext = Path.GetExtension(name);
        if (VideoExts.Contains(ext)) return ("Video", 0xFF8B5CF6);
        if (ImageExts.Contains(ext)) return ("Image", 0xFF14B8A6);
        if (ArchiveExts.Contains(ext)) return ("Archive / Package", 0xFFF59E0B);
        if (ExecutableExts.Contains(ext)) return ("App / Binary", 0xFFEF4444);
        if (DocumentExts.Contains(ext)) return ("Document", 0xFF0EA5E9);
        if (AudioExts.Contains(ext)) return ("Audio", 0xFFEC4899);
        return ("Other", 0xFF64748B);
    }

    /// <summary>Determines a folder's accent color from its largest direct/nested category or a pleasant deterministic palette.</summary>
    public static uint FolderColor(FolderScan.Node node)
    {
        if (!node.IsFolder) return Classify(node.Name, isFolder: false).ColorArgb;
        uint[] palette = [0xFF3B82F6, 0xFF6366F1, 0xFF0EA5E9, 0xFF10B981, 0xFF8B5CF6, 0xFFF59E0B, 0xFF06B6D4, 0xFFEC4899];
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(node.Name);
        return palette[Math.Abs(hash) % palette.Length];
    }

    public static IEnumerable<FolderScan.Node> EnumerateFiles(IEnumerable<FolderScan.Node> roots, CancellationToken cancel)
    {
        var stack = new Stack<FolderScan.Node>();
        foreach (FolderScan.Node root in roots)
            stack.Push(root);

        while (stack.TryPop(out FolderScan.Node? current))
        {
            cancel.ThrowIfCancellationRequested();
            if (!current.IsFolder)
            {
                yield return current;
                continue;
            }
            foreach (FolderScan.Node child in current.Children)
            {
                if (child.IsFolder) stack.Push(child);
                else yield return child;
            }
        }
    }

    public static FolderScan.SearchResult FindLargestFiles(
        IEnumerable<FolderScan.Node> roots,
        string query,
        string? extensionFilter,
        int maximum,
        CancellationToken cancel)
    {
        string normalizedExt = string.IsNullOrWhiteSpace(extensionFilter)
            ? ""
            : extensionFilter.StartsWith('.') ? extensionFilter : "." + extensionFilter;
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        bool byPath = hasQuery && (query.Contains('\\') || query.Contains('/'));
        string q = byPath ? query.Replace('/', '\\') : query;

        var smallestFirst = Comparer<FolderScan.Node>.Create((a, b) =>
        {
            int c = a.Size.CompareTo(b.Size);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(b.Name, a.Name);
        });
        var heap = new PriorityQueue<FolderScan.Node, FolderScan.Node>(smallestFirst);
        int total = 0;

        foreach (FolderScan.Node file in EnumerateFiles(roots, cancel))
        {
            if (normalizedExt.Length > 0)
            {
                string ext = Path.GetExtension(file.Name);
                if (normalizedExt == "(no extension)")
                {
                    if (ext.Length != 0) continue;
                }
                else if (!ext.Equals(normalizedExt, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            if (hasQuery && !(byPath ? file.FullPath : file.Name).Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;

            total++;
            if (heap.Count < maximum) heap.Enqueue(file, file);
            else heap.EnqueueDequeue(file, file);
        }

        var results = new FolderScan.Node[heap.Count];
        for (int i = results.Length - 1; i >= 0; i--)
            results[i] = heap.Dequeue();
        return new FolderScan.SearchResult(results, total);
    }

    public static FileTypeSummary[] SummarizeFileTypes(
        IEnumerable<FolderScan.Node> roots,
        string query,
        CancellationToken cancel)
    {
        var totals = new Dictionary<string, (int Count, ulong Bytes)>(StringComparer.OrdinalIgnoreCase);
        ulong grandTotal = 0;

        foreach (FolderScan.Node file in EnumerateFiles(roots, cancel))
        {
            string ext = Path.GetExtension(file.Name);
            string key = string.IsNullOrEmpty(ext) ? "(no extension)" : ext.ToLowerInvariant();
            if (totals.TryGetValue(key, out var existing))
                totals[key] = (existing.Count + 1, existing.Bytes + file.Size);
            else
                totals[key] = (1, file.Size);
            grandTotal += file.Size;
        }

        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        return totals
            .Where(pair => !hasQuery || pair.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Classify("file" + pair.Key, isFolder: false).Category.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair => pair.Value.Bytes)
            .ThenByDescending(pair => pair.Value.Count)
            .Take(250)
            .Select(pair =>
            {
                var (category, color) = Classify("file" + pair.Key, isFolder: false);
                double pct = grandTotal > 0 ? pair.Value.Bytes * 100.0 / grandTotal : 0;
                return new FileTypeSummary(pair.Key, category, pair.Value.Count, pair.Value.Bytes, pct, color);
            })
            .ToArray();
    }

    /// <summary>
    /// Computes a squarified treemap layout (Bruls, Huizing, van Wijk) bounded to the top N tiles
    /// plus an optional summary tile for remaining smaller items.
    /// </summary>
    public static TreemapTile[] ComputeTreemap(
        IReadOnlyList<TreemapInput> inputs,
        double width,
        double height,
        int maxTiles = 80)
    {
        if (width < 8 || height < 8 || inputs.Count == 0)
            return [];

        var sorted = inputs
            .Where(i => i.SizeBytes > 0)
            .OrderByDescending(i => i.SizeBytes)
            .ToList();
        if (sorted.Count == 0) return [];

        ulong totalBytes = 0;
        foreach (TreemapInput item in sorted) totalBytes += item.SizeBytes;
        if (totalBytes == 0) return [];

        if (sorted.Count > maxTiles)
        {
            ulong otherBytes = 0;
            int otherCount = sorted.Count - (maxTiles - 1);
            for (int i = maxTiles - 1; i < sorted.Count; i++)
                otherBytes += sorted[i].SizeBytes;
            sorted.RemoveRange(maxTiles - 1, otherCount);
            if (otherBytes > 0)
            {
                sorted.Add(new TreemapInput(
                    $"{otherCount:N0} smaller items",
                    "",
                    otherBytes,
                    IsFolder: false,
                    ColorArgb: 0xFF475569,
                    Node: null));
            }
        }

        double totalArea = width * height;
        var items = sorted
            .Select(item => (Input: item, Area: item.SizeBytes / (double)totalBytes * totalArea))
            .ToList();

        var tiles = new List<TreemapTile>(items.Count);
        Squarify(items, 0, 0, 0, width, height, totalBytes, tiles);
        return tiles.ToArray();
    }

    private static void Squarify(
        List<(TreemapInput Input, double Area)> items,
        int startIndex,
        double x,
        double y,
        double width,
        double height,
        ulong totalBytes,
        List<TreemapTile> output)
    {
        int index = startIndex;
        while (index < items.Count && width > 0.5 && height > 0.5)
        {
            double shortSide = Math.Min(width, height);
            var row = new List<(TreemapInput Input, double Area)> { items[index++] };
            double rowArea = row[0].Area;

            while (index < items.Count)
            {
                var next = items[index];
                double currentWorst = WorstAspectRatio(row, rowArea, shortSide);
                double nextWorst = WorstAspectRatioWith(row, next.Area, rowArea + next.Area, shortSide);
                if (nextWorst <= currentWorst)
                {
                    row.Add(next);
                    rowArea += next.Area;
                    index++;
                }
                else
                {
                    break;
                }
            }

            if (width >= height)
            {
                double stripWidth = rowArea / height;
                double cursorY = y;
                foreach (var (input, area) in row)
                {
                    double tileHeight = stripWidth > 0 ? area / stripWidth : 0;
                    output.Add(new TreemapTile(input, x, cursorY, stripWidth, tileHeight, input.SizeBytes * 100.0 / totalBytes));
                    cursorY += tileHeight;
                }
                x += stripWidth;
                width -= stripWidth;
            }
            else
            {
                double stripHeight = rowArea / width;
                double cursorX = x;
                foreach (var (input, area) in row)
                {
                    double tileWidth = stripHeight > 0 ? area / stripHeight : 0;
                    output.Add(new TreemapTile(input, cursorX, y, tileWidth, stripHeight, input.SizeBytes * 100.0 / totalBytes));
                    cursorX += tileWidth;
                }
                y += stripHeight;
                height -= stripHeight;
            }
        }
    }

    private static double WorstAspectRatio(List<(TreemapInput Input, double Area)> row, double rowArea, double side)
    {
        if (row.Count == 0 || rowArea <= 0 || side <= 0) return double.MaxValue;
        double minA = double.MaxValue, maxA = 0;
        foreach (var item in row)
        {
            if (item.Area < minA) minA = item.Area;
            if (item.Area > maxA) maxA = item.Area;
        }
        double sideSq = side * side;
        double areaSq = rowArea * rowArea;
        return Math.Max(sideSq * maxA / areaSq, areaSq / (sideSq * Math.Max(minA, 1e-6)));
    }

    private static double WorstAspectRatioWith(List<(TreemapInput Input, double Area)> row, double extraArea, double newRowArea, double side)
    {
        if (newRowArea <= 0 || side <= 0) return double.MaxValue;
        double minA = extraArea, maxA = extraArea;
        foreach (var item in row)
        {
            if (item.Area < minA) minA = item.Area;
            if (item.Area > maxA) maxA = item.Area;
        }
        double sideSq = side * side;
        double areaSq = newRowArea * newRowArea;
        return Math.Max(sideSq * maxA / areaSq, areaSq / (sideSq * Math.Max(minA, 1e-6)));
    }

    // ---- Safe Recycle Bin deletion -------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public nint hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOp);

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    // Without the last flag, FOF_NOCONFIRMATION also answers yes to permanently deleting an item the
    // Recycle Bin can't hold, such as one larger than the bin.
    internal const ushort RecycleFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT | FOF_WANTNUKEWARNING;

    /// <summary>
    /// Moves a non-system file or folder to the Windows Recycle Bin. When the bin can't hold it, Windows asks
    /// before deleting anything permanently. Drives without a Recycle Bin are refused. A bin turned off in
    /// Windows is not detected: Windows then deletes at once.
    /// </summary>
    public static void SendToRecycleBin(string path, nint ownerWindow = 0)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (FolderScan.IsProtectedSystem(full))
            throw new IOException("Protected Windows folders and system files cannot be removed.");
        if (Path.GetPathRoot(full) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
            throw new IOException("A whole drive cannot be moved to the Recycle Bin.");
        if (!HasRecycleBin(full))
            throw new IOException("This drive has no Recycle Bin, so the item was left unchanged.");
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("That item no longer exists.", full);

        int result = 0;
        bool cancelled = false;
        // Shell file operations, and the warning they can show, expect a single-threaded COM apartment.
        var shell = new Thread(() =>
        {
            var op = new SHFILEOPSTRUCTW
            {
                hwnd = ownerWindow,
                wFunc = FO_DELETE,
                pFrom = full + "\0\0",
                fFlags = RecycleFlags,
            };
            result = SHFileOperationW(ref op);
            cancelled = op.fAnyOperationsAborted != 0;
        });
        shell.SetApartmentState(ApartmentState.STA);
        shell.Start();
        shell.Join();
        if (cancelled)
            throw new IOException("Cancelled; it was left unchanged.");
        if (result != 0)
            throw new IOException($"Windows couldn't move this item to the Recycle Bin (error {result}).");
        if (File.Exists(full) || Directory.Exists(full))
            throw new IOException("Some files are in use and were left in place.");
    }

    /// <summary>
    /// Windows permanently deletes from network drives without its usual warning, and removable drives normally
    /// have no Recycle Bin, so only fixed drives count.
    /// </summary>
    internal static bool HasRecycleBin(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal)
            && new DriveInfo(root).DriveType == DriveType.Fixed;
    }
}
