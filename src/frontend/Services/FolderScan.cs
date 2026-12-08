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
        // A drive holds millions of nodes. A nullable ulong takes 16 bytes; a value and a
        // flag packed beside IsFolder take 8, about 35 MB less for a full system drive.
        private ulong _allocated;
        private bool _hasAllocated;
        public ulong? Allocated
        {
            get => _hasAllocated ? _allocated : null;
            set { _hasAllocated = value.HasValue; _allocated = value.GetValueOrDefault(); }
        }
        private List<Node>? _children;
        public List<Node> Children => _children ??= new List<Node>();
    }

    internal sealed class Result
    {
        public required Node Root { get; init; }
        public List<string> Log { get; } = new();
        private int _folderCount, _fileCount, _skipped;
        public int FolderCount => _folderCount;
        public int FileCount => _fileCount;
        public int Skipped => _skipped;
        internal void CountFolder() => Interlocked.Increment(ref _folderCount);
        internal void CountFile() => Interlocked.Increment(ref _fileCount);
        internal int CountSkip() => Interlocked.Increment(ref _skipped);
        /// <summary>
        /// One string per distinct name while scanning. A system drive repeats names a lot
        /// (about 4.3 million entries share 1.4 million names), so this keeps roughly half
        /// the name memory. Dropped when the scan finishes.
        /// </summary>
        internal NamePool? Names { get; set; } = new();
    }

    /// <summary>A shared string per name, safe to use from several scanning threads.</summary>
    internal sealed class NamePool
    {
        private const int Stripes = 64;
        private readonly HashSet<string>[] _sets = Enumerable.Range(0, Stripes).Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();

        public string Intern(string name)
        {
            HashSet<string> set = _sets[(uint)name.GetHashCode() % Stripes];
            lock (set)
            {
                if (set.TryGetValue(name, out string? shared)) return shared;
                set.Add(name);
                return name;
            }
        }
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
        new ParallelTree(result, NtfsClusterSize(fullRoot), cancel, progress, onFolder, onChild).Run(WorkerCount(fullRoot));
        Finish(result, fullRoot);
        return result;
    }

    /// <summary>
    /// Walks a tree with several threads. Each folder is one piece of work: a thread lists it, adds its files,
    /// and queues its subfolders. A folder is finished when its own listing and every subfolder are, and only
    /// then is its size added to its parent and reported, exactly as a single-threaded walk would report it.
    /// Work is taken newest first, so threads stay deep in one branch and the first folders finish early.
    /// </summary>
    private sealed class ParallelTree(Result result, ulong ntfsCluster, CancellationToken cancel, Action<string>? progress,
        Action<Node>? onFolder, Action<Node>? onChild)
    {
        private readonly Stack<Walk> _work = new();
        private readonly object _gate = new();
        // Callers see one callback at a time, as they did when one thread walked the tree.
        private readonly object _report = new();
        private bool _done;
        private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;

        public void Run(int workers)
        {
            _work.Push(new Walk(result.Root));
            using CancellationTokenRegistration stop = cancel.Register(() => Stop(null));
            var threads = new Thread[Math.Max(0, workers - 1)];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(Work, 256 * 1024) { IsBackground = true, Name = "Folder scan", Priority = ThreadPriority.BelowNormal };
                threads[i].Start();
            }
            Work();
            foreach (Thread thread in threads) thread.Join();
            _failure?.Throw();
            cancel.ThrowIfCancellationRequested();
        }

        private void Stop(Exception? error)
        {
            lock (_gate)
            {
                if (error is not null) _failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                _done = true;
                Monitor.PulseAll(_gate);
            }
        }

        private void Work()
        {
            var subfolders = new List<Walk>();
            while (true)
            {
                Walk walk;
                lock (_gate)
                {
                    while (_work.Count == 0 && !_done) Monitor.Wait(_gate);
                    if (_done) return;
                    walk = _work.Pop();
                }
                try
                {
                    List(walk, subfolders);
                    if (subfolders.Count > 0)
                    {
                        lock (_gate)
                        {
                            // Pushed last to first, so the first (likeliest largest) is taken first.
                            for (int i = subfolders.Count - 1; i >= 0; i--) _work.Push(subfolders[i]);
                            Monitor.PulseAll(_gate);
                        }
                        subfolders.Clear();
                    }
                    Release(walk);
                }
                catch (Exception error)
                {
                    Stop(error is OperationCanceledException && cancel.IsCancellationRequested ? null : error);
                    return;
                }
            }
        }

        private void List(Walk walk, List<Walk> subfolders)
        {
            cancel.ThrowIfCancellationRequested();
            bool root = walk.Node.Parent is null;
            try
            {
                // Recheck directory attributes before opening it. File metadata comes
                // from enumeration, so this check costs one lookup per directory.
                if ((File.GetAttributes(walk.Node.FullPath) & FileAttributes.ReparsePoint) != 0)
                {
                    NoteSkip(result, walk.Node.FullPath, "link or junction");
                    lock (walk) MarkAllocationUnknown(walk);
                    return;
                }
                IEnumerable<Entry> entries = Enumerate(walk.Node.FullPath);
                if (root)
                    entries = entries.OrderBy(entry => ScanRank(entry.Name)).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
                int count = 0;
                foreach (Entry entry in entries)
                {
                    if ((++count & 255) == 0) cancel.ThrowIfCancellationRequested();
                    Node node;
                    lock (walk)
                    {
                        if (!TryAdd(result, walk.Node, walk.Scope, entry, out node)) continue;
                    }
                    if (node.IsFolder)
                    {
                        Interlocked.Increment(ref walk.Pending);
                        subfolders.Add(new Walk(node, walk));
                        if (progress is not null) lock (_report) progress(node.FullPath);
                        continue;
                    }
                    if (entry.Id != default && (entry.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
                        node.Allocated = ReadCompressedAllocation(node.FullPath);
                    else if (ntfsCluster != 0 && node.Allocated < ntfsCluster)
                        node.Allocated = 0; // NTFS reports the rounded resident attribute length in directory information.
                    lock (walk) IncludeAllocation(walk, entry.Id, node.Allocated);
                    if (root && onChild is not null) lock (_report) onChild(node);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                NoteSkip(result, walk.Node.FullPath, error.Message);
                lock (walk) MarkAllocationUnknown(walk);
            }
        }

        /// <summary>Drops one claim on a folder; the last one finishes it, then its parent, and so on up.</summary>
        private void Release(Walk walk)
        {
            for (Walk? done = walk; done is not null && Interlocked.Decrement(ref done.Pending) == 0; done = done.Parent)
            {
                if (done.Parent is { } parent)
                {
                    lock (parent) FinishFolder(done, parent, cancel);
                }
                else FinishFolder(done, null, cancel);
                done.SharedAllocations = done.Parent is null ? done.SharedAllocations : null;
                lock (_report)
                {
                    onFolder?.Invoke(done.Node);
                    if (done.Parent?.Parent is null && done.Parent is not null) onChild?.Invoke(done.Node);
                }
                if (done.Parent is null) Stop(null);
            }
        }
    }

    /// <summary>
    /// Threads for one walk. A spinning disk loses time to seeks when asked for several folders at once, a network
    /// drive mostly waits on round trips, and a solid-state drive answers several requests in parallel.
    /// </summary>
    private static int WorkerCount(string root)
    {
        int cores = Environment.ProcessorCount;
        try
        {
            if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(root)!).DriveType == DriveType.Network)
                return Math.Clamp(cores * 2, 8, 16);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
        return IncursSeekPenalty(root) switch
        {
            true => 2,
            false => Math.Clamp(cores, 2, 16),
            null => Math.Clamp(cores / 2, 2, 4),
        };
    }

    private static bool? IncursSeekPenalty(string root)
    {
        if (!OperatingSystem.IsWindows() || Path.GetPathRoot(root) is not { Length: 3 } drive) return null;
        using SafeFileHandle volume = CreateFileW(@"\\.\" + drive[..2], 0, 3, 0, 3, 0, 0);
        if (volume.IsInvalid) return null;
        var query = new StoragePropertyQuery { PropertyId = 7 /* seek penalty */, QueryType = 0 /* standard */ };
        return DeviceIoControl(volume, 0x002D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref query, Marshal.SizeOf<StoragePropertyQuery>(),
            out SeekPenaltyDescriptor answer, Marshal.SizeOf<SeekPenaltyDescriptor>(), out _, 0) && answer.Size >= 9
            ? answer.IncursSeekPenalty != 0 : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekPenaltyDescriptor
    {
        public int Version;
        public int Size;
        public byte IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input, int inputSize,
        out SeekPenaltyDescriptor output, int outputSize, out int returned, nint overlapped);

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
        string name = result.Names?.Intern(entry.Name) ?? entry.Name;
        node = new Node { Name = name, Parent = parent, IsFolder = directory, Size = directory ? 0 : entry.Length,
            Allocated = directory ? null : entry.Allocated };
        parent.Children.Add(node);
        if (directory)
            result.CountFolder();
        else
        {
            parent.Size += node.Size;
            result.CountFile();
        }
        return true;
    }

    private sealed class Walk(Node node, Walk? parent = null)
    {
        public Node Node { get; } = node;
        public Walk? Parent { get; } = parent;
        public ProtectionScope Scope { get; } = GetScope(node.FullPath);
        public ulong AllocatedBytes { get; set; }
        public bool AllocationUnknown { get; set; }
        public Dictionary<FileIdentity, ulong>? SharedAllocations { get; set; }
        /// <summary>The folder's own listing plus each subfolder still being measured (parallel walk only).</summary>
        public int Pending = 1;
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
        int skipped = result.CountSkip();
        // shortcut: the log keeps the first 200 skips; raise the cap when a fix needs every blocked path.
        if (skipped <= 200)
        {
            lock (result.Log) result.Log.Add($"{Stamp()} Skipped {path}: {reason}");
        }
        else if (skipped == 201)
        {
            lock (result.Log) result.Log.Add($"{Stamp()} Further skipped paths are counted but not listed");
        }
    }

    private static void Finish(Result result, string root)
    {
        result.Names = null;
        result.Log.Add($"{Stamp()} Finished {root}: {result.FolderCount} folders, {result.FileCount} files, {result.Skipped} skipped, {result.Root.Size} bytes");
    }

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
