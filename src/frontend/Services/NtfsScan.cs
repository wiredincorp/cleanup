using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cleanup.Services;

internal static partial class FolderScan
{
    /// <summary>Read the file table on a mounted NTFS drive. Publish rows only after a complete read.</summary>
    internal static Result? TryReadNtfs(string root, CancellationToken cancel, Action<string> progress,
        Action<Node> onFolder, out string? unavailable)
    {
        unavailable = null;
        Result result;
        List<Node> finished;
        try
        {
            if (!OperatingSystem.IsWindows() || root.Length != 3 || !char.IsAsciiLetter(root[0])
                || root[1] != ':' || root[2] != '\\')
            {
                unavailable = "A mounted drive letter is required.";
                return null;
            }

            progress($"Reading the NTFS file table on {root}");
            var index = NtfsFileTable.Read(root, cancel, progress);
            (result, finished) = BuildNtfsTree(root, index, cancel);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or OverflowException)
        {
            unavailable = error.Message;
            return null;
        }

        foreach (Node folder in finished)
        {
            cancel.ThrowIfCancellationRequested();
            onFolder(folder);
        }
        return result;
    }

    internal static (Result Result, List<Node> Finished) BuildNtfsTree(string root, NtfsFileTable table, CancellationToken cancel)
    {
        table.AttachExtendedNames(cancel);
        var result = new Result { Root = new Node { Name = root, FullPath = root, IsFolder = true } };
        result.Log.Add($"{Stamp()} Scanning {root} directly from the NTFS file table");
        if (table.RootId is not ulong rootId)
            throw new IOException("The NTFS root directory could not be verified.");

        var finished = new List<Node>();
        var pending = new Stack<(Walk Walk, List<NtfsLink> Links, int Offset)>();
        var visited = new HashSet<ulong> { rootId };
        pending.Push((new Walk(result.Root), table.Children(rootId), 0));
        while (pending.TryPop(out var frame))
        {
            cancel.ThrowIfCancellationRequested();
            Node parent = frame.Walk.Node;
            if (frame.Offset == frame.Links.Count)
            {
                FinishFolder(frame.Walk, pending.TryPeek(out var ancestor) ? ancestor.Walk : null, cancel);
                finished.Add(parent);
                continue;
            }

            NtfsLink link = frame.Links[frame.Offset];
            pending.Push((frame.Walk, frame.Links, frame.Offset + 1));
            bool directory = (link.Attributes & FileAttributes.Directory) != 0;
            if (directory && visited.Contains(link.Id))
                throw new IOException("A directory has multiple parents in the NTFS file table.");
            if (!TryAdd(result, parent, frame.Walk.Scope, new Entry(link.Name, link.Attributes, link.Size, link.Allocated), out Node node))
                continue;
            if (directory)
            {
                visited.Add(link.Id);
                pending.Push((new Walk(node), table.Children(link.Id), 0));
            }
            else
            {
                if (link.NeedsSize)
                {
                    // The first unnamed data extent can be in a different record.
                    // Ask Windows for the length of these exceptional files.
                    var info = new FileInfo(node.FullPath);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("A file became a link during the NTFS scan.");
                    node.Size = (ulong)info.Length;
                    parent.Size += node.Size;
                }
                IncludeAllocation(frame.Walk, link.MayBeShared ? new FileIdentity(link.Id) : default, node.Allocated);
            }
        }

        Finish(result, root);
        return (result, finished);
    }
}

internal readonly record struct NtfsLink(ulong Id, string Name, FileAttributes Attributes, ulong Size, bool NeedsSize,
    ulong? Allocated, bool MayBeShared);

/// <summary>Reads NTFS file records from the data runs of $MFT. All volume access is read-only.</summary>
internal sealed class NtfsFileTable
{
    private const uint GetNtfsVolumeData = 0x00090064;
    private const int BufferSize = 1024 * 1024;
    // Microsoft documents the update-sequence stride as 512 bytes, including
    // on drives whose physical sectors are larger.
    private const int FixupStride = 512;
    private const long MaxRecords = 4_000_000;
    private const ulong RecordNumberMask = 0x0000_FFFF_FFFF_FFFF;
    private const uint AttributeList = 0x20, StandardInformation = 0x10, FileNameAttribute = 0x30, Data = 0x80;
    private const int InUse = 1, DirectoryRecord = 2;
    private readonly Dictionary<ulong, List<NtfsLink>> _children = new();
    private readonly Dictionary<ulong, (FileAttributes Flags, ulong? Size, ulong? Allocated)> _extended = new();
    private readonly Dictionary<ulong, (ulong Size, ulong? Allocated)> _extendedData = new();
    private readonly List<(ulong Id, ulong Parent, string Name)> _extraNames = new();
    private readonly HashSet<(ulong Id, ulong Parent, string Name)> _extendedNames = new();
    private static readonly List<NtfsLink> EmptyLinks = new();
    public ulong? RootId { get; private set; }

    public List<NtfsLink> Children(ulong id) => _children.GetValueOrDefault(id) ?? EmptyLinks;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputLength,
        byte* output, uint outputLength, out uint received, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(SafeFileHandle handle, long offset, out long position, uint method);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadFile(SafeFileHandle handle, byte* buffer, uint count, out uint read, nint overlapped);

    public static unsafe NtfsFileTable Read(string root, CancellationToken cancel, Action<string> progress)
    {
        using SafeFileHandle volume = CreateFileW(@"\\.\" + root[..2], 0x8000_0000, 7, 0, 3, 0, 0);
        if (volume.IsInvalid) throw new Win32Exception();

        Span<byte> geometry = stackalloc byte[256];
        fixed (byte* output = geometry)
        {
            if (!DeviceIoControl(volume, GetNtfsVolumeData, 0, 0, output, (uint)geometry.Length, out uint received, 0))
                throw new Win32Exception();
            if (received < 96) throw InvalidTable();
            if (received < 104 || U32(geometry, 96) < 8 || U16(geometry, 100) != 3 || U16(geometry, 102) > 1)
                throw new IOException("This NTFS version is outside the fast scan's supported range.");
        }

        long clusters = checked((long)U64(geometry, 16));
        int sector = checked((int)U32(geometry, 40));
        int cluster = checked((int)U32(geometry, 44));
        int recordSize = checked((int)U32(geometry, 48));
        long validBytes = checked((long)U64(geometry, 56));
        long firstCluster = checked((long)U64(geometry, 64));
        if (sector is not (512 or 4096) || cluster < sector || cluster > 65_536 || BufferSize % cluster != 0
            || cluster % sector != 0 || recordSize < 512 || recordSize > 65_536 || recordSize % 512 != 0
            || validBytes < recordSize * 6L || validBytes % recordSize != 0 || validBytes / recordSize > MaxRecords
            || firstCluster <= 0 || firstCluster >= clusters)
        {
            throw new IOException("This NTFS file table layout is outside the fast scan's supported limits.");
        }

        var table = new NtfsFileTable();
        byte* buffer = (byte*)NativeMemory.AlignedAlloc(BufferSize, 65_536);
        try
        {
            cancel.ThrowIfCancellationRequested();
            int bootstrapBytes = (recordSize + cluster - 1) / cluster * cluster;
            ReadRange(volume, buffer, checked(firstCluster * cluster), bootstrapBytes);
            Span<byte> first = new(buffer, recordSize);
            List<(long Start, long Clusters)> runs = ReadRuns(first, FixupStride, clusters);
            if (runs.Count == 0 || runs[0].Start != firstCluster || runs[0].Clusters < bootstrapBytes / cluster)
                throw InvalidTable();

            long processed = 0;
            ulong recordNumber = 0;
            int carried = 0;
            byte[] carry = new byte[recordSize];
            foreach ((long start, long count) in runs)
            {
                long runBytes = checked(count * cluster);
                for (long offset = 0; offset < runBytes && processed < validBytes;)
                {
                    cancel.ThrowIfCancellationRequested();
                    int wanted = (int)Math.Min(BufferSize, Math.Min(runBytes - offset, validBytes - processed));
                    int read = (wanted + cluster - 1) / cluster * cluster;
                    ReadRange(volume, buffer, checked(start * cluster + offset), read);
                    table.AppendRecords(new Span<byte>(buffer, wanted), carry, ref carried, ref recordNumber, cancel);
                    offset += read;
                    processed += wanted;
                    if (processed / BufferSize % 16 == 0)
                        progress($"Reading the NTFS file table on {root} ({processed * 100 / validBytes}%)");
                }
                if (processed == validBytes && carried == 0) return table;
            }
            throw InvalidTable();
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    internal void AppendRecords(Span<byte> bytes, Span<byte> carry, ref int carried, ref ulong recordNumber, CancellationToken cancel)
    {
        if (carried > 0)
        {
            int take = Math.Min(carry.Length - carried, bytes.Length);
            bytes[..take].CopyTo(carry[carried..]);
            carried += take;
            bytes = bytes[take..];
            if (carried < carry.Length) return;
            AddRecord(carry, recordNumber++, FixupStride);
        }

        while (bytes.Length >= carry.Length)
        {
            cancel.ThrowIfCancellationRequested();
            AddRecord(bytes[..carry.Length], recordNumber++, FixupStride);
            bytes = bytes[carry.Length..];
        }
        bytes.CopyTo(carry);
        carried = bytes.Length;
    }

    private static unsafe void ReadRange(SafeFileHandle volume, byte* buffer, long offset, int count)
    {
        if (!SetFilePointerEx(volume, offset, out _, 0) || !ReadFile(volume, buffer, (uint)count, out uint read, 0))
            throw new Win32Exception();
        if (read != count) throw InvalidTable();
    }

    internal static List<(long Start, long Clusters)> ReadRuns(Span<byte> record, int stride, long totalClusters)
    {
        ApplyFixup(record, stride);
        int at = FirstAttribute(record);
        int used = UsedBytes(record);
        List<(long, long)>? runs = null;
        while (NextAttribute(record[..used], ref at, out Span<byte> attribute, out uint kind))
        {
            if (kind == AttributeList)
                throw new IOException("This NTFS file table uses extended attributes.");
            if (kind != Data || attribute[9] != 0) continue;
            if (runs is not null || attribute.Length < 64 || attribute[8] != 1 || U64(attribute, 16) != 0)
                throw InvalidTable();
            int cursor = U16(attribute, 32);
            if (cursor < 64 || cursor >= attribute.Length) throw InvalidTable();
            runs = new();
            long cluster = 0;
            bool terminated = false;
            while (cursor < attribute.Length)
            {
                byte header = attribute[cursor++];
                if (header == 0) { terminated = true; break; }
                int lengthBytes = header & 15;
                int displacementBytes = header >> 4;
                if (lengthBytes is < 1 or > 8 || displacementBytes is < 1 or > 8
                    || cursor + lengthBytes + displacementBytes > attribute.Length)
                    throw InvalidTable();
                long length = checked((long)Variable(attribute.Slice(cursor, lengthBytes), signed: false));
                cursor += lengthBytes;
                cluster = checked(cluster + unchecked((long)Variable(attribute.Slice(cursor, displacementBytes), signed: true)));
                cursor += displacementBytes;
                if (length <= 0 || cluster <= 0 || cluster >= totalClusters || length > totalClusters - cluster)
                    throw InvalidTable();
                runs.Add((cluster, length));
            }
            if (!terminated) throw InvalidTable();
            long virtualClusters = checked((long)U64(attribute, 24) + 1);
            if (runs.Sum(run => run.Item2) != virtualClusters) throw InvalidTable();
        }
        if (runs is null) throw InvalidTable();
        long previousEnd = 0;
        foreach ((long start, long length) in runs.OrderBy(run => run.Item1))
        {
            if (start < previousEnd) throw InvalidTable();
            previousEnd = start + length;
        }
        return runs;
    }

    internal void AddRecord(Span<byte> record, ulong number, int stride)
    {
        if (number < 16 && number != 5) return; // NTFS's own metadata records.
        if (!record[..4].SequenceEqual("FILE"u8) || (U16(record, 22) & InUse) == 0) return;
        ApplyFixup(record, stride);
        ulong baseId = U64(record, 32);
        if (baseId != 0)
        {
            int next = FirstAttribute(record);
            Span<byte> extendedAttributes = record[..UsedBytes(record)];
            while (NextAttribute(extendedAttributes, ref next, out Span<byte> attribute, out uint kind))
            {
                if (kind == FileNameAttribute && ReadName(attribute) is { } link)
                    _extraNames.Add((baseId, link.Parent, link.Name));
                else if (kind == Data && attribute[9] == 0 && ReadData(attribute) is { } data)
                {
                    if (!_extendedData.TryAdd(baseId, data)) throw InvalidTable();
                }
            }
            return;
        }
        bool directory = (U16(record, 22) & DirectoryRecord) != 0;
        ulong id = number | ((ulong)U16(record, 16) << 48);
        if (number == 5)
        {
            if (!directory) throw InvalidTable();
            RootId = id;
            return;
        }

        int at = FirstAttribute(record);
        int used = UsedBytes(record);
        FileAttributes? attributes = null;
        ulong? size = null;
        ulong? allocated = null;
        bool extended = false;
        while (NextAttribute(record[..used], ref at, out Span<byte> attribute, out uint kind))
        {
            if (kind == StandardInformation)
                attributes = (FileAttributes)U32(Resident(attribute), 32);
            else if (kind == AttributeList)
                extended = true;
            else if (!directory && kind == Data && attribute[9] == 0 && ReadData(attribute) is { } data)
                (size, allocated) = data;
        }

        if (attributes is null) throw InvalidTable();
        FileAttributes flags = attributes.Value | (directory ? FileAttributes.Directory : 0);
        at = FirstAttribute(record);
        if (!extended && size is null) allocated = 0;
        if (extended)
            _extended[id] = (flags, size, allocated);
        bool mayBeShared = extended || U16(record, 18) > 1;
        (ulong Parent, string Name)? firstLink = null;
        while (NextName(record[..used], ref at, out ulong parent, out string? name))
        {
            if ((parent & RecordNumberMask) == number) continue;
            if (extended)
            {
                _extraNames.Add((id, parent, name!));
                continue;
            }
            if (firstLink is { } first && first.Parent == parent && first.Name == name) continue;
            firstLink ??= (parent, name!);
            AddLink(id, parent, name!, flags, size, allocated, extended, mayBeShared);
        }
    }

    internal void AttachExtendedNames(CancellationToken cancel)
    {
        foreach ((ulong id, ulong parent, string name) in _extraNames)
        {
            cancel.ThrowIfCancellationRequested();
            if ((parent & RecordNumberMask) != (id & RecordNumberMask)
                && _extended.TryGetValue(id, out var metadata) && _extendedNames.Add((id, parent, name)))
            {
                if (metadata.Size is null && _extendedData.TryGetValue(id, out var data))
                    (metadata.Size, metadata.Allocated) = data;
                AddLink(id, parent, name, metadata.Flags, metadata.Size, metadata.Allocated, extended: true, mayBeShared: true);
            }
        }
        _extraNames.Clear();
        _extended.Clear();
        _extendedData.Clear();
        _extendedNames.Clear();
    }

    private void AddLink(ulong id, ulong parent, string name, FileAttributes flags, ulong? size, ulong? allocated, bool extended, bool mayBeShared)
    {
        if (!_children.TryGetValue(parent, out List<NtfsLink>? siblings))
        {
            siblings = new List<NtfsLink>();
            _children.Add(parent, siblings);
        }
        bool needsSize = (flags & FileAttributes.Directory) == 0 && size is null && extended;
        siblings.Add(new NtfsLink(id, name, flags, size ?? 0, needsSize, allocated, mayBeShared));
    }

    private static bool NextName(Span<byte> record, ref int at, out ulong parent, out string? name)
    {
        while (NextAttribute(record, ref at, out Span<byte> attribute, out uint kind))
        {
            if (kind != FileNameAttribute || ReadName(attribute) is not { } link) continue;
            (parent, name) = link;
            return true;
        }

        parent = 0;
        name = null;
        return false;
    }

    private static (ulong Parent, string Name)? ReadName(ReadOnlySpan<byte> attribute)
    {
        ReadOnlySpan<byte> value = Resident(attribute);
        if (value.Length < 66 || value[65] > 3) throw InvalidTable();
        if (value[65] == 2) return null; // DOS short alias for another entry.
        if (value[64] == 0 || value[64] * 2 > value.Length - 66) throw InvalidTable();
        string name = new(MemoryMarshal.Cast<byte, char>(value.Slice(66, value[64] * 2)));
        if (name is "." or ".." || name.AsSpan().ContainsAny("\\/:*?\"<>|\0")) throw InvalidTable();
        return (U64(value, 0), name);
    }

    private static (ulong Size, ulong? Allocated)? ReadData(ReadOnlySpan<byte> attribute)
    {
        if (attribute[8] == 0) return ((ulong)Resident(attribute).Length, 0); // Shares the file record.
        if (attribute[8] != 1 || attribute.Length < 64) throw InvalidTable();
        if (U64(attribute, 16) != 0) return null; // A later extent doesn't have stream sizes.
        ushort flags = U16(attribute, 12);
        ulong? allocated = (flags & 0x80ff) == 0 ? U64(attribute, 40)
            : attribute.Length >= 72 && U16(attribute, 32) >= 72 ? U64(attribute, 64) : null;
        return (U64(attribute, 48), allocated);
    }

    private static void ApplyFixup(Span<byte> record, int stride)
    {
        if (!record[..4].SequenceEqual("FILE"u8) || record.Length % stride != 0) throw InvalidTable();
        int offset = U16(record, 4);
        int count = U16(record, 6);
        if (count != record.Length / stride + 1 || offset < 8 || offset + count * 2 > stride - 2)
            throw InvalidTable();
        ushort sequence = U16(record, offset);
        for (int index = 1; index < count; index++)
        {
            int tail = index * stride - 2;
            if (U16(record, tail) != sequence)
                throw new IOException("An NTFS file record changed while it was being read.");
            record.Slice(offset + index * 2, 2).CopyTo(record.Slice(tail, 2));
        }
    }

    private static int UsedBytes(ReadOnlySpan<byte> record)
    {
        int used = checked((int)U32(record, 24));
        return used >= 48 && used <= record.Length ? used : throw InvalidTable();
    }

    private static int FirstAttribute(ReadOnlySpan<byte> record)
    {
        int at = U16(record, 20);
        return at >= 42 && at <= UsedBytes(record) - 4 ? at : throw InvalidTable();
    }

    private static bool NextAttribute(Span<byte> record, ref int at, out Span<byte> attribute, out uint kind)
    {
        kind = U32(record, at);
        attribute = default;
        if (kind == uint.MaxValue) return false;
        int length = checked((int)U32(record, at + 4));
        if (length < 24 || length > record.Length - at || (length & 7) != 0)
            throw InvalidTable();
        attribute = record.Slice(at, length);
        at += length;
        return true;
    }

    private static ReadOnlySpan<byte> Resident(ReadOnlySpan<byte> attribute)
    {
        int length = checked((int)U32(attribute, 16));
        int offset = U16(attribute, 20);
        if (attribute[8] != 0 || offset < 24 || length > attribute.Length - offset) throw InvalidTable();
        return attribute.Slice(offset, length);
    }

    private static ulong Variable(ReadOnlySpan<byte> bytes, bool signed)
    {
        ulong value = signed && (bytes[^1] & 0x80) != 0 ? ulong.MaxValue : 0;
        for (int index = bytes.Length - 1; index >= 0; index--)
            value = (value << 8) | bytes[index];
        return value;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int at) =>
        bytes.Length - at >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]) : throw InvalidTable();
    private static uint U32(ReadOnlySpan<byte> bytes, int at) =>
        bytes.Length - at >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]) : throw InvalidTable();
    private static ulong U64(ReadOnlySpan<byte> bytes, int at) =>
        bytes.Length - at >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]) : throw InvalidTable();
    private static IOException InvalidTable() => new("The NTFS file table has an unsupported or incomplete record.");
}
