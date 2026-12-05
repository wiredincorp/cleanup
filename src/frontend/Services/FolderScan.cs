using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cleanup.Services;

/// <summary>
/// Walks one folder tree and lists its children by size, name, or path.
/// Retains names and sizes for in-memory search.
/// </summary>
internal static partial class FolderScan
{
    internal enum Column { Size, Name, Path, Allocated }

    internal sealed class Node
    {
        public string Name { get; init; } = "";
        private string? _fullPath;
        public string FullPath
        {
            get => _fullPath ??= Parent is null ? Name : Path.Join(Parent.FullPath, Name);
            init => _fullPath = value;
        }
        public Node? Parent { get; init; }
        public bool IsFolder { get; init; }
        public ulong Size { get; set; }
        public ulong? Allocated { get; set; }
        private List<Node>? _children;
        public List<Node> Children => _children ??= new List<Node>();
    }

    internal sealed class Result
    {
        public required Node Root { get; init; }
        public List<string> Log { get; } = new();
        public int FolderCount { get; set; }
        public int FileCount { get; set; }
        public int Skipped { get; set; }
    }

    public static Result Read(string root, CancellationToken cancel, Action<string>? progress = null, Action<Node>? onFolder = null,
        Action<Node>? onChild = null) =>
        ReadTree(root, cancel, progress, onFolder, onChild);

    private static Result ReadTree(string root, CancellationToken cancel, Action<string>? progress,
        Action<Node>? onFolder, Action<Node>? onChild)
    {
        string fullRoot = Path.GetFullPath(root);
        var result = new Result
        {
            Root = new Node
            {
                Name = DisplayName(fullRoot),
                FullPath = fullRoot,
                IsFolder = true,
            },
        };
        result.Log.Add($"{Stamp()} Scanning {fullRoot}");
        ulong ntfsCluster = NtfsClusterSize(fullRoot);
        var pending = new Stack<Walk>();
        pending.Push(new Walk(result.Root));
        try
        {
            while (pending.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                Walk walk = pending.Peek();
                try
                {
                    if (walk.Entries is null)
                    {
                        // Recheck directory attributes before opening it. File metadata comes
                        // from enumeration, so this check costs one lookup per directory.
                        if ((File.GetAttributes(walk.Node.FullPath) & FileAttributes.ReparsePoint) != 0)
                        {
                            NoteSkip(result, walk.Node.FullPath, "link or junction");
                            MarkAllocationUnknown(walk);
                            FinishWalk(pending, onFolder, onChild, cancel);
                            continue;
                        }
                        IEnumerable<Entry> entries = Enumerate(walk.Node.FullPath);
                        if (onChild is not null && walk.Node.Parent is null)
                            entries = entries.Select(entry => { cancel.ThrowIfCancellationRequested(); return entry; })
                                .OrderBy(entry => ScanRank(entry.Name)).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
                        walk.Entries = entries.GetEnumerator();
                    }
                    if (walk.Entries.MoveNext())
                    {
                        Entry entry = walk.Entries.Current;
                        if (!TryAdd(result, walk.Node, walk.Scope, entry, out Node node))
                            continue;
                        if (node.IsFolder)
                        {
                            pending.Push(new Walk(node));
                            progress?.Invoke(node.FullPath);
                        }
                        else
                        {
                            if (entry.Id != default && (entry.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
                                node.Allocated = ReadCompressedAllocation(node.FullPath);
                            else if (ntfsCluster != 0 && node.Allocated < ntfsCluster)
                                node.Allocated = 0; // NTFS reports the rounded resident attribute length in directory information.
                            IncludeAllocation(walk, entry.Id, node.Allocated);
                            if (walk.Node.Parent is null) onChild?.Invoke(node);
                        }
                        continue;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    NoteSkip(result, walk.Node.FullPath, error.Message);
                    MarkAllocationUnknown(walk);
                }

                FinishWalk(pending, onFolder, onChild, cancel);
            }
        }
        finally
        {
            while (pending.Count > 0)
            {
                pending.Pop().Dispose();
            }
        }

        Finish(result, fullRoot);
        return result;
    }

    /// <summary>
    /// Measures each child of <paramref name="root"/> and reports it when that child's size is final.
    /// Likely-large folders are measured first. The caller sorts, so a bigger folder can still move above one already shown.
    /// </summary>
    public static Result ReadStreaming(string root, CancellationToken cancel, Action<Node> onChild, Action<string>? progress = null) =>
        ReadTree(root, cancel, progress, null, onChild);

    public static IReadOnlyList<Node> Rows(Node scope, string? query, Column column, bool descending) =>
        Find([], scope, query?.Trim() ?? "", column, descending, int.MaxValue, CancellationToken.None).Nodes;

    internal sealed record SearchResult(Node[] Nodes, int Total);

    /// <summary>Searches a snapshot of completed folders or browses a completed subtree.</summary>
    public static SearchResult Find(IReadOnlyList<Node> completed, Node? scope, string query, Column sort,
        bool descending, int maximum, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        bool searching = query.Length > 0;
        bool byPath = query.Contains('\\') || query.Contains('/');
        if (byPath) query = query.Replace('/', '\\');
        IEnumerable<Node> source = scope is not null
            ? searching ? Descendants(scope) : scope.Children
            : searching ? WithFiles(completed) : completed;

        // Only retain as many matches as the list can display.
        Comparer<Node> order = NodeOrder(sort, descending);
        var worstFirst = Comparer<Node>.Create((left, right) => order.Compare(right, left));
        var best = new PriorityQueue<Node, Node>(worstFirst);
        int count = 0;
        foreach (Node node in source)
        {
            cancel.ThrowIfCancellationRequested();
            if (searching && !(byPath ? node.FullPath : node.Name).Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            count++;
            if (best.Count < maximum)
                best.Enqueue(node, node);
            else
                best.EnqueueDequeue(node, node);
        }

        var results = new Node[best.Count];
        for (int index = results.Length - 1; index >= 0; index--)
            results[index] = best.Dequeue();
        return new SearchResult(results, count);
    }

    private static Comparer<Node> NodeOrder(Column column, bool descending) =>
        Comparer<Node>.Create((left, right) =>
        {
            int order = column switch
            {
                Column.Name => StringComparer.OrdinalIgnoreCase.Compare(left!.Name, right!.Name),
                Column.Path => StringComparer.OrdinalIgnoreCase.Compare(left!.FullPath, right!.FullPath),
                Column.Allocated => Nullable.Compare(left!.Allocated, right!.Allocated),
                _ => left!.Size.CompareTo(right!.Size),
            };
            if (column == Column.Allocated && left!.Allocated.HasValue != right!.Allocated.HasValue)
                return left.Allocated.HasValue ? -1 : 1;
            return order == 0 ? StringComparer.OrdinalIgnoreCase.Compare(left!.Name, right!.Name)
                : descending ? -Math.Sign(order) : order;
        });

    private static IEnumerable<Node> WithFiles(IReadOnlyList<Node> completed)
    {
        foreach (Node folder in completed)
        {
            yield return folder;
            if (!folder.IsFolder) continue;
            foreach (Node child in folder.Children)
            {
                if (!child.IsFolder)
                    yield return child;
            }
        }
    }

    private static IEnumerable<Node> Descendants(Node scope)
    {
        var pending = new Stack<Node>();
        pending.Push(scope);
        while (pending.TryPop(out Node? folder))
        {
            foreach (Node node in folder.Children)
            {
                yield return node;
                if (node.IsFolder) pending.Push(node);
            }
        }
    }

    private readonly record struct FileIdentity(ulong Low, ulong High = 0);
    private readonly record struct Entry(string Name, FileAttributes Attributes, ulong Length,
        ulong? Allocated = null, FileIdentity Id = default);
    private enum ProtectionScope { Drive, ProgramFiles, Protected, Other }

    private static readonly EnumerationOptions ScanOptions = new()
    {
        BufferSize = 64 * 1024,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    private static IEnumerable<Entry> Enumerate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var entries = EnumerateWindows(path).GetEnumerator();
            if (entries.MoveNext())
            {
                do { yield return entries.Current; } while (entries.MoveNext());
                yield break;
            }
        }

        foreach (Entry entry in new FileSystemEnumerable<Entry>(path,
            static (ref FileSystemEntry item) => new Entry(item.FileName.ToString(), item.Attributes, (ulong)item.Length), ScanOptions))
            yield return entry;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, [Out] byte[] buffer, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint freeClusters, out uint clusters);

    private static string WindowsPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static ulong NtfsClusterSize(string path)
    {
        if (!OperatingSystem.IsWindows() || Path.GetPathRoot(path) is not { Length: 3 } root) return 0;
        try
        {
            return new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                && GetDiskFreeSpaceW(root, out uint sectors, out uint bytes, out _, out _) ? (ulong)sectors * bytes : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static ulong? ReadCompressedAllocation(string path)
    {
        // Directory information can report the reserved range instead of physical clusters, or a stale value.
        uint low = GetCompressedFileSizeW(WindowsPath(path), out uint high);
        return low != uint.MaxValue || Marshal.GetLastWin32Error() == 0 ? ((ulong)high << 32) | low : null;
    }

    private static IEnumerable<Entry> EnumerateWindows(string path)
    {
        const int directoryInfo = 19, restartInfo = 20, noMoreFiles = 18;
        const uint listDirectory = 1, shareAll = 7, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using SafeFileHandle handle = CreateFileW(WindowsPath(path), listDirectory, shareAll, 0, openExisting, backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) yield break;

        // Pool the buffer because a depth-first walk keeps a directory cursor open at each level.
        const int bufferSize = 64 * 1024;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            int infoClass = restartInfo;
            while (GetFileInformationByHandleEx(handle, infoClass, buffer, bufferSize))
            {
                infoClass = directoryInfo;
                int offset = 0;
                int next;
                do
                {
                    Entry entry = ReadDirectoryEntry(buffer.AsSpan(offset, bufferSize - offset), out next);
                    if (entry.Name is not ("." or "..")) yield return entry;
                    offset += next;
                }
                while (next != 0);
            }
            if (infoClass == directoryInfo && Marshal.GetLastWin32Error() != noMoreFiles)
                throw new IOException("Windows stopped returning entries before the end of the directory.");
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Entry ReadDirectoryEntry(ReadOnlySpan<byte> data, out int next)
    {
        const int nameOffset = 88;
        if (data.Length < nameOffset) throw new IOException("Windows returned incomplete directory information.");
        next = BinaryPrimitives.ReadInt32LittleEndian(data);
        int length = BinaryPrimitives.ReadInt32LittleEndian(data[60..]);
        if (length < 2 || (length & 1) != 0 || length > data.Length - nameOffset
            || (next != 0 && (next < nameOffset + length || next > data.Length - nameOffset)))
            throw new IOException("Windows returned an invalid directory entry.");
        string name = new(MemoryMarshal.Cast<byte, char>(data.Slice(nameOffset, length)));
        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(data[56..]);
        long logical = BinaryPrimitives.ReadInt64LittleEndian(data[40..]);
        long allocated = BinaryPrimitives.ReadInt64LittleEndian(data[48..]);
        var id = new FileIdentity(BinaryPrimitives.ReadUInt64LittleEndian(data[72..]), BinaryPrimitives.ReadUInt64LittleEndian(data[80..]));
        return new Entry(name, attributes, (ulong)Math.Max(0, logical),
            allocated >= 0 && (allocated == 0 || id != default) ? (ulong)allocated : null, id);
    }

    private static bool TryAdd(Result result, Node parent, ProtectionScope scope, Entry entry, out Node node)
    {
        bool link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        if (link || IsProtectedEntry(scope, entry.Name) ||
            (scope == ProtectionScope.Drive && (entry.Attributes & FileAttributes.System) != 0))
        {
            NoteSkip(result, Path.Join(parent.FullPath, entry.Name), link ? "link or junction" : "needed for Windows");
            node = null!;
            return false;
        }

        bool directory = (entry.Attributes & FileAttributes.Directory) != 0;
        node = new Node { Name = entry.Name, Parent = parent, IsFolder = directory, Size = directory ? 0 : entry.Length,
            Allocated = directory ? null : entry.Allocated };
        parent.Children.Add(node);
        if (directory)
            result.FolderCount++;
        else
        {
            parent.Size += node.Size;
            result.FileCount++;
        }
        return true;
    }

    private sealed class Walk(Node node)
    {
        public Node Node { get; } = node;
        public ProtectionScope Scope { get; } = GetScope(node.FullPath);
        public IEnumerator<Entry>? Entries { get; set; }
        public ulong AllocatedBytes { get; set; }
        public bool AllocationUnknown { get; set; }
        public Dictionary<FileIdentity, ulong>? SharedAllocations { get; set; }
        public void Dispose() => Entries?.Dispose();
    }

    private static void FinishWalk(Stack<Walk> pending, Action<Node>? onFolder, Action<Node>? onChild, CancellationToken cancel)
    {
        Walk done = pending.Pop();
        done.Dispose();
        FinishFolder(done, pending.TryPeek(out Walk? parent) ? parent : null, cancel);
        onFolder?.Invoke(done.Node);
        if (parent is not null && parent.Node.Parent is null) onChild?.Invoke(done.Node);
    }

    private static void IncludeAllocation(Walk folder, FileIdentity id, ulong? bytes)
    {
        if (folder.AllocationUnknown) return;
        if (bytes is not ulong size)
            MarkAllocationUnknown(folder);
        else if (size == 0)
            return;
        else if (id == default || (folder.SharedAllocations ??= new()).TryAdd(id, size))
            folder.AllocatedBytes += size;
        else if (folder.SharedAllocations[id] != size)
            MarkAllocationUnknown(folder);
    }

    private static void MarkAllocationUnknown(Walk folder)
    {
        folder.AllocationUnknown = true;
        folder.SharedAllocations = null;
    }

    private static void FinishFolder(Walk done, Walk? parent, CancellationToken cancel)
    {
        done.Node.Allocated = done.AllocationUnknown ? null : done.AllocatedBytes;
        if (parent is null) return;
        parent.Node.Size += done.Node.Size;
        if (parent.AllocationUnknown) return;
        if (done.AllocationUnknown)
        {
            MarkAllocationUnknown(parent);
            return;
        }
        parent.AllocatedBytes += done.AllocatedBytes;
        if (done.SharedAllocations is not { } childLinks) return;
        if (parent.SharedAllocations is not { } parentLinks)
        {
            parent.SharedAllocations = childLinks;
            return;
        }
        // Move the smaller set into the larger one. A link contributes once to every subtree that contains it.
        if (parentLinks.Count < childLinks.Count)
        {
            parent.SharedAllocations = childLinks;
            (parentLinks, childLinks) = (childLinks, parentLinks);
        }
        foreach ((FileIdentity id, ulong bytes) in childLinks)
        {
            cancel.ThrowIfCancellationRequested();
            if (parentLinks.TryAdd(id, bytes)) continue;
            if (parentLinks[id] != bytes)
            {
                MarkAllocationUnknown(parent);
                return;
            }
            parent.AllocatedBytes -= bytes;
        }
    }

    internal static bool IsProtectedSystem(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.GetDirectoryName(full) is { } parent && IsProtectedEntry(GetScope(parent), Path.GetFileName(full));
    }

    internal static void ValidateSelectedFolder(string path)
    {
        for (string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); current is not null; current = Path.GetDirectoryName(current))
        {
            if (IsProtectedSystem(current))
                throw new IOException("This folder is needed for Windows.");
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("This path no longer points to a folder.");
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("This folder is reached through a link or junction.");
        }
    }

    private static ProtectionScope GetScope(string path)
    {
        ReadOnlySpan<char> relative = path.AsSpan(Path.GetPathRoot(path.AsSpan()).Length).TrimStart(Path.DirectorySeparatorChar);
        if (relative.IsEmpty)
            return ProtectionScope.Drive;
        int separator = relative.IndexOf(Path.DirectorySeparatorChar);
        ReadOnlySpan<char> first = separator < 0 ? relative : relative[..separator];
        if (IsSystemFolder(first))
            return ProtectionScope.Protected;
        if (!first.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase))
            return ProtectionScope.Other;
        if (separator < 0)
            return ProtectionScope.ProgramFiles;
        ReadOnlySpan<char> second = relative[(separator + 1)..];
        separator = second.IndexOf(Path.DirectorySeparatorChar);
        if (separator >= 0) second = second[..separator];
        return IsWindowsComponent(second) ? ProtectionScope.Protected : ProtectionScope.Other;
    }

    private static bool IsProtectedEntry(ProtectionScope scope, ReadOnlySpan<char> name) =>
        scope == ProtectionScope.Protected
        || (scope == ProtectionScope.Drive && IsSystemFolder(name))
        || (scope == ProtectionScope.ProgramFiles && IsWindowsComponent(name))
        || name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase)
        || name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
        || name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemFolder(ReadOnlySpan<char> name) =>
        name.Equals("Windows", StringComparison.OrdinalIgnoreCase)
        || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Recovery", StringComparison.OrdinalIgnoreCase)
        || name.Equals("$WinREAgent", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Config.Msi", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Boot", StringComparison.OrdinalIgnoreCase)
        || name.Equals("EFI", StringComparison.OrdinalIgnoreCase);

    private static bool IsWindowsComponent(ReadOnlySpan<char> name) =>
        name.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ModifiableWindowsApps", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Windows Defender", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Windows NT", StringComparison.OrdinalIgnoreCase);

    private static void NoteSkip(Result result, string path, string reason)
    {
        result.Skipped++;
        // shortcut: the log keeps the first 200 skips; raise the cap when a fix needs every blocked path.
        if (result.Skipped <= 200)
        {
            result.Log.Add($"{Stamp()} Skipped {path}: {reason}");
        }
        else if (result.Skipped == 201)
        {
            result.Log.Add($"{Stamp()} Further skipped paths are counted but not listed");
        }
    }

    private static void Finish(Result result, string root) =>
        result.Log.Add($"{Stamp()} Finished {root}: {result.FolderCount} folders, {result.FileCount} files, {result.Skipped} skipped, {result.Root.Size} bytes");

    private static readonly string[] FirstFolders = ["Users", "Program Files", "Program Files (x86)", "Windows", "Games", "Steam", "XboxGames", "ProgramData"];

    private static int ScanRank(string name)
    {
        int index = Array.FindIndex(FirstFolders, item => item.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? FirstFolders.Length : index;
    }

    private static string DisplayName(string path)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return name.Length == 0 ? path : name;
    }

    private static string Stamp() => DateTime.Now.ToString("HH:mm:ss");
}
