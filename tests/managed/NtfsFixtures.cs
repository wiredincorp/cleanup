using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Cleanup.Services;
using Microsoft.Win32.SafeHandles;

internal static class NtfsFixtures
{
    private static ulong Reference(int number, ushort sequence = 1) => ((ulong)sequence << 48) | (uint)number;

    public static void BuildsTheExpectedFolderTree()
    {
        var table = new NtfsFileTable();
        table.AddRecord(Record(3), 5, 512);
        table.AddRecord(Record(3, Information(FileAttributes.Directory), Name(Reference(5), "Games")), 16, 512);
        table.AddRecord(Record(1, Information(FileAttributes.Archive), Name(Reference(16), "game.rom"),
            Name(Reference(16), "GAME~1.ROM", 2), Resident(0x20, []), Resident(0x80, new byte[25])), 17, 512);
        byte[] extension = Record(1, Name(Reference(5), "Second link.rom"), Name(Reference(16), "game.rom"));
        Write64(extension, 32, Reference(17));
        table.AddRecord(extension, 35, 512);
        table.AddRecord(Record(1, Information(FileAttributes.Archive), Name(Reference(16, 2), "stale.rom"), Resident(0x80, new byte[5])), 18, 512);
        table.AddRecord(Record(3, Information(FileAttributes.ReparsePoint), Name(Reference(5), "Redirect")), 19, 512);
        table.AddRecord(Record(3, Information(FileAttributes.Directory), Name(Reference(5), "Windows")), 20, 512);
        table.AddRecord(Record(1, Information(FileAttributes.Archive), Name(Reference(20), "protected.bin"), Resident(0x80, new byte[7])), 21, 512);

        var (result, finished) = FolderScan.BuildNtfsTree(@"X:\", table, CancellationToken.None);
        Require(result.FileCount == 2 && result.FolderCount == 1 && result.Root.Size == 50 && result.Skipped == 2);
        Require(finished.Select(node => node.FullPath).SequenceEqual([@"X:\Games", @"X:\"]));
        Require(result.Root.Children.Single(node => node.IsFolder).Size == 25);
        Require(result.Root.Children.Count == 2);
    }

    public static void ValidatesDataRunsAndRecordFixups()
    {
        var data = new byte[72];
        Write32(data, 0, 0x80);
        Write32(data, 4, (uint)data.Length);
        data[8] = 1;
        Write64(data, 24, 2);
        Write16(data, 32, 64);
        byte[] mapping = [0x11, 2, 40, 0x11, 1, 0xf8, 0]; // Two clusters at 40, one at 32.
        mapping.CopyTo(data, 64);
        Require(NtfsFileTable.ReadRuns(Record(1, data), 512, 200).SequenceEqual([(40L, 2L), (32L, 1L)]));

        byte[] torn = Record(1, Information(FileAttributes.Archive), Name(Reference(5), "broken.rom"));
        torn[^1] ^= 1;
        try
        {
            new NtfsFileTable().AddRecord(torn, 16, 512);
        }
        catch (IOException)
        {
            return;
        }
        throw new InvalidOperationException("A torn MFT record was accepted.");
    }

    public static void CheckRecordAllocation()
    {
        var table = new NtfsFileTable();
        table.AddRecord(Record(3), 5, 512);
        table.AddRecord(Record(3, Information(FileAttributes.Directory), Name(Reference(5), "A")), 16, 512);
        table.AddRecord(Record(3, Information(FileAttributes.Directory), Name(Reference(5), "B")), 17, 512);
        byte[] shared = Record(1, Information(FileAttributes.SparseFile), Name(Reference(16), "large.bin"),
            Name(Reference(17), "linked.bin"), Resident(0x20, []));
        Write16(shared, 18, 2);
        table.AddRecord(shared, 18, 512);
        table.AddRecord(Record(1, Information(FileAttributes.Compressed), Name(Reference(5), "compressed.bin"),
            Nonresident(64 * 1024, 8192, 1)), 19, 512);
        byte[] extent = Record(1, Nonresident(1024 * 1024, 4096, 0x8000));
        Write64(extent, 32, Reference(18));
        table.AddRecord(extent, 20, 512);
        var (result, _) = FolderScan.BuildNtfsTree(@"X:\", table, CancellationToken.None);
        Require(result.Root.Size == 2 * 1024 * 1024 + 64 * 1024 && result.Root.Allocated == 12_288);
        Require(result.Root.Children.Where(node => node.IsFolder).All(node => node.Allocated == 4096));
    }

    public static void CheckDirectoryAllocation()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Directory.CreateTempSubdirectory("cleanup-allocation-").FullName;
        try
        {
            if (new DriveInfo(Path.GetPathRoot(root)!).DriveFormat != "NTFS") return;
            string first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            string file = Path.Combine(first, "sparse.bin");
            using (FileStream data = File.Create(file))
            {
                Require(DeviceIoControl(data.SafeFileHandle, 0x900C4, 0, 0, 0, 0, out _, 0));
                data.SetLength(1024 * 1024);
                data.WriteByte(1);
                data.Position = data.Length - 1;
                data.WriteByte(1);
                data.Flush(flushToDisk: true);
            }
            Require(CreateHardLinkW(Path.Combine(second, "linked.bin"), file, 0));
            File.WriteAllText(Path.Combine(first, "resident.txt"), "12345");
            FolderScan.Node tree = FolderScan.Read(root, CancellationToken.None).Root;
            FolderScan.Node a = tree.Children.Single(node => node.Name == "first");
            FolderScan.Node b = tree.Children.Single(node => node.Name == "second");
            ulong? resident = a.Children.Single(node => node.Name == "resident.txt").Allocated;
            if (resident != 0)
                throw new InvalidOperationException($"Resident allocation {resident}; folder allocations {a.Allocated}, {b.Allocated}, {tree.Allocated}.");
            if (!(a.Allocated is > 0 and < 1024 * 1024 && a.Allocated == b.Allocated && tree.Allocated == b.Allocated))
            {
                uint nativeSize = GetCompressedFileSizeW(file, out _);
                byte[] bytes = File.ReadAllBytes(file);
                throw new InvalidOperationException($"Sparse allocation {a.Allocated}, {b.Allocated}, {tree.Allocated}; GetCompressedFileSize {nativeSize}, {File.GetAttributes(file)}, boundary bytes {bytes[0]}, {bytes[^1]}.");
            }
            Require(tree.Size == 2 * 1024 * 1024 + 5);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string file, nint attributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize,
        nint output, uint outputSize, out uint returned, nint overlapped);

    private static byte[] Nonresident(ulong logical, ulong physical, ushort dataFlags)
    {
        var attribute = new byte[80];
        Write32(attribute, 0, 0x80);
        Write32(attribute, 4, (uint)attribute.Length);
        attribute[8] = 1;
        Write16(attribute, 12, dataFlags);
        Write16(attribute, 32, 72);
        Write64(attribute, 40, logical);
        Write64(attribute, 48, logical);
        Write64(attribute, 64, physical);
        return attribute;
    }

    private static byte[] Record(ushort flags, params byte[][] attributes)
    {
        var record = new byte[1024];
        "FILE"u8.CopyTo(record);
        Write16(record, 4, 48);
        Write16(record, 6, 3);
        Write16(record, 16, 1);
        Write16(record, 20, 56);
        Write16(record, 22, flags);
        Write16(record, 48, 0xf123);
        Write16(record, 510, 0xf123);
        Write16(record, 1022, 0xf123);
        int at = 56;
        foreach (byte[] attribute in attributes)
        {
            attribute.CopyTo(record, at);
            at += attribute.Length;
        }
        Write32(record, at, uint.MaxValue);
        Write32(record, 24, (uint)(at + 8));
        return record;
    }

    private static byte[] Information(FileAttributes flags)
    {
        var info = new byte[48];
        Write32(info, 32, (uint)flags);
        return Resident(0x10, info);
    }

    private static byte[] Name(ulong parent, string name, byte nameSpace = 1)
    {
        byte[] text = Encoding.Unicode.GetBytes(name);
        var value = new byte[66 + text.Length];
        Write64(value, 0, parent);
        value[64] = (byte)name.Length;
        value[65] = nameSpace;
        text.CopyTo(value, 66);
        return Resident(0x30, value);
    }

    private static byte[] Resident(uint kind, byte[] value)
    {
        byte[] attribute = new byte[(24 + value.Length + 7) / 8 * 8];
        Write32(attribute, 0, kind);
        Write32(attribute, 4, (uint)attribute.Length);
        Write32(attribute, 16, (uint)value.Length);
        Write16(attribute, 20, 24);
        value.CopyTo(attribute, 24);
        return attribute;
    }

    private static void Write16(byte[] data, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
    private static void Write32(byte[] data, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
    private static void Write64(byte[] data, int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(at), value);

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("The NTFS fixture did not match the expected index.");
    }
}
