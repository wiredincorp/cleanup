using Cleanup.Services;
using System.Text.Json;

int passed = 0;
void Check(string name, Action test) { test(); Console.WriteLine($"PASS {name}"); passed++; }
void Expect<T>(Action test) where T : Exception { try { test(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
void Assert(bool value) { if (!value) throw new Exception("Assertion failed"); }
ReleaseVersion V(string value) => ReleaseVersion.Parse(value) ?? throw new Exception(value);

Check("Windows folder scan counts hard-linked allocation once per subtree and reads sparse allocation", NtfsFixtures.CheckDirectoryAllocation);
Check("NTFS size on disk uses physical allocation for sparse and compressed records", NtfsFixtures.CheckRecordAllocation);
Check("emulator disc IDs, regions, catalog titles and covers resolve from local metadata", GameFixtures.CheckEmulators);
Check("GOG install metadata verifies the game ID, primary executable and path containment", GameFixtures.CheckGog);
Check("Xbox marker and install manifest distinguish registered GDK games from apps and partial installs", GameFixtures.CheckXbox);

Check("Steam metadata stays compatible", () => Assert(KeyValues.Parse("\"LibraryFolders\" { \"path\" \"D:\\\\games\" }")["libraryfolders"] is Dictionary<string, object>));
Check("deep metadata raises a recoverable exception", () => Expect<FormatException>(() => KeyValues.Parse(string.Concat(Enumerable.Repeat("a {", 50_000)))));
Check("oversized and unterminated metadata is rejected", () => { Expect<FormatException>(() => KeyValues.Parse(new string('a', 1024 * 1024 + 1))); Expect<FormatException>(() => KeyValues.Parse("\"unfinished")); });
Check("semantic release ordering", () => {
    string[] versions = ["1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0"];
    for (int i = 1; i < versions.Length; i++) Assert(V(versions[i-1]).CompareTo(V(versions[i])) < 0);
    Assert(V("v0.1.5-rc.1").CompareTo(V("v0.1.5-rc.2")) < 0);
    Assert(V("1.2.3+build").CompareTo(V("1.2.3")) == 0);
    Assert(ReleaseVersion.Parse("1.0.0-rc.01") is null);
});
Check("updates respect stable and preview channels", () => {
    using JsonDocument releases = JsonDocument.Parse("""[{"draft":false,"prerelease":true,"tag_name":"v0.1.5-rc.2","html_url":"https://github.com/test/app/releases/tag/v0.1.5-rc.2"},{"draft":false,"prerelease":false,"tag_name":"v0.1.4","html_url":"https://github.com/test/app/releases/tag/v0.1.4"}]""");
    var repo = new Uri("https://github.com/test/app");
    Assert(UpdateCheck.SelectNewer(releases.RootElement, repo, V("0.1.5-rc.1"))?.Tag == "v0.1.5-rc.2");
    Assert(UpdateCheck.SelectNewer(releases.RootElement, repo, V("0.1.3"))?.Tag == "v0.1.4");
    Assert(UpdateCheck.SelectNewer(releases.RootElement, repo, V("0.1.4")) is null);
});
Check("updates download only this release's own files and find the right one for each kind of copy", () => {
    using JsonDocument releases = JsonDocument.Parse("""
        [{"draft":false,"prerelease":false,"tag_name":"v0.2.0","html_url":"https://github.com/test/app/releases/tag/v0.2.0","assets":[
          {"name":"Cleanup.exe","size":10,"browser_download_url":"https://github.com/test/app/releases/download/v0.2.0/Cleanup.exe"},
          {"name":"cleanup-0.2.0-windows-x64-setup.exe","size":20,"browser_download_url":"https://github.com/test/app/releases/download/v0.2.0/cleanup-0.2.0-windows-x64-setup.exe"},
          {"name":"SHA256SUMS.txt","size":30,"browser_download_url":"https://github.com/test/app/releases/download/v0.2.0/SHA256SUMS.txt"},
          {"name":"evil.exe","size":1,"browser_download_url":"https://example.com/test/app/releases/download/v0.2.0/evil.exe"},
          {"name":"other.exe","size":1,"browser_download_url":"https://github.com/other/app/releases/download/v0.2.0/other.exe"},
          {"name":"old.exe","size":1,"browser_download_url":"https://github.com/test/app/releases/download/v0.1.0/old.exe"},
          {"name":"..\\escape.exe","size":1,"browser_download_url":"https://github.com/test/app/releases/download/v0.2.0/escape.exe"}]}]
        """);
    var release = UpdateCheck.SelectNewer(releases.RootElement, new Uri("https://github.com/test/app"), V("0.1.0")) ?? throw new Exception("No release");
    Assert(release.Assets.Select(a => a.Name).SequenceEqual(["Cleanup.exe", "cleanup-0.2.0-windows-x64-setup.exe", "SHA256SUMS.txt"]));
    Assert(UpdateCheck.PickAsset(release, UpdateKind.Portable)?.Name == "Cleanup.exe" && UpdateCheck.PickAsset(release, UpdateKind.Portable)?.Size == 10);
    Assert(UpdateCheck.PickAsset(release, UpdateKind.Installer)?.Name == "cleanup-0.2.0-windows-x64-setup.exe");
    Assert(UpdateCheck.PickAsset(release, UpdateKind.None) is null);
    using JsonDocument bare = JsonDocument.Parse("""[{"draft":false,"prerelease":false,"tag_name":"v0.2.0","html_url":"https://github.com/test/app/releases/tag/v0.2.0"}]""");
    Assert(UpdateCheck.SelectNewer(bare.RootElement, new Uri("https://github.com/test/app"), V("0.1.0"))?.Assets.Count == 0);
});
Check("update checksums are read from SHA256SUMS lists, with or without a byte order mark", () => {
    string hash = new('a', 64), other = new('B', 64);
    string sums = $"﻿{other}  Cleanup-Notices.zip\r\n{hash}  Cleanup.exe\r\n{other} *cleanup-0.2.0-windows-x64-setup.exe\n";
    Assert(UpdateCheck.FindChecksum(sums, "Cleanup.exe") == hash);
    Assert(UpdateCheck.FindChecksum(sums, "cleanup.EXE") == hash);
    Assert(UpdateCheck.FindChecksum(sums, "cleanup-0.2.0-windows-x64-setup.exe") == other.ToLowerInvariant());
    Assert(UpdateCheck.FindChecksum(sums, "missing.exe") is null);
    Assert(UpdateCheck.FindChecksum("not-a-hash  Cleanup.exe", "Cleanup.exe") is null);
    Assert(UpdateCheck.FindChecksum(new string('z', 64) + "  Cleanup.exe", "Cleanup.exe") is null);
});
Check("a running Cleanup.exe is swapped for its update, and put back when the copy fails", () => {
    string folder = Path.Combine(Path.GetTempPath(), $"cleanup-update-swap-{Guid.NewGuid():N}");
    Directory.CreateDirectory(folder);
    string executable = Path.Combine(folder, "Cleanup.exe"), update = Path.Combine(folder, "update.bin");
    // A real running program, so the swap is tested against Windows' lock on running files.
    File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), executable);
    byte[] original = File.ReadAllBytes(executable);
    File.WriteAllBytes(update, [1, 2, 3, 4]);
    using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable, "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
    try
    {
        Expect<IOException>(() => File.WriteAllBytes(executable, [0]));
        string aside = UpdateInstall.ReplaceRunningExecutable(executable, update);
        Assert(File.ReadAllBytes(executable).SequenceEqual(new byte[] { 1, 2, 3, 4 }) && File.ReadAllBytes(aside).SequenceEqual(original));
        Assert(!UpdateInstall.RemoveLeftovers(executable) && File.Exists(aside));

        // A second update while the first old copy still runs sets the newer copy aside under another name.
        File.WriteAllBytes(update, [5, 6]);
        string second = UpdateInstall.ReplaceRunningExecutable(executable, update);
        Assert(second != aside && File.ReadAllBytes(executable).SequenceEqual(new byte[] { 5, 6 }));

        // A failed copy leaves the program where it was.
        Expect<FileNotFoundException>(() => UpdateInstall.ReplaceRunningExecutable(executable, Path.Combine(folder, "missing.bin")));
        Assert(File.ReadAllBytes(executable).SequenceEqual(new byte[] { 5, 6 }));

        running.Kill();
        running.WaitForExit();
        Assert(UpdateInstall.RemoveLeftovers(executable) && Directory.GetFiles(folder, "*.old").Length == 0 && File.Exists(executable));
    }
    finally
    {
        if (!running.HasExited) running.Kill();
        running.WaitForExit();
        Directory.Delete(folder, recursive: true);
    }
});
Check("timed out storage work is reused and capped", () => {
    var flights = new SingleFlight<string, int>(1);
    using var release = new ManualResetEventSlim();
    Task<int> first = flights.Run("drive", () => { release.Wait(); return 7; });
    try {
        for (int i = 0; i < 100; i++) Assert(ReferenceEquals(first, flights.Run("drive", () => 9)));
        Expect<IOException>(() => flights.Run("another", () => 9).GetAwaiter().GetResult());
    } finally { release.Set(); first.GetAwaiter().GetResult(); }
    Assert(flights.Run("another", () => 9).GetAwaiter().GetResult() == 9);
});
Check("metadata read limits apply before allocation", () => {
    string root = Path.Combine(AppContext.BaseDirectory, "fixtures"); Directory.CreateDirectory(root);
    string file = Path.Combine(root, "large.dat");
    try { using (var stream = File.Create(file)) stream.SetLength(1024 * 1024 + 1); Expect<IOException>(() => BoundedMetadata.ReadBytes(file)); }
    finally { File.Delete(file); }
});
Check("execution history decodes a program path and its last run", () => {
    Assert(RecentActivity.Rot13(@"P:\Ncc\ncc.rkr") == @"C:\App\app.exe");
    var data = new byte[72];
    DateTime ran = new(2026, 10, 20, 15, 4, 0, DateTimeKind.Local);
    BitConverter.GetBytes(ran.ToFileTime()).CopyTo(data, 60);
    Assert(RecentActivity.LastExecuted(data) == ran);
    Assert(RecentActivity.LastExecuted(new byte[16]) is null);
    string? system = RecentActivity.ToExecutablePath(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\notepad.exe");
    Assert(system is not null && system.EndsWith(@"\notepad.exe", StringComparison.OrdinalIgnoreCase));
    Assert(RecentActivity.ToExecutablePath("UEME_CTLSESSION") is null);
});
Check("running and recent programs match their own folder only", () => {
    string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    string mine = Path.Combine(programs, "Mine");
    string mineExe = Path.Combine(mine, "mine.exe");
    var last = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase) { [mineExe] = DateTime.Now.AddHours(-3) };
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    RecentActivity.RunHit broad = RecentActivity.Match([Path.Combine(programs, "Other", "other.exe")], last, names, programs, mineExe);
    Assert(!broad.Running && broad.LastRan == last[mineExe]);
    Assert(RecentActivity.Match([Path.Combine(programs, "Other", "other.exe")], last, names, programs, null).LastRan is null);
    RecentActivity.RunHit hit = RecentActivity.Match([mineExe], last, names, mine, Path.Combine(programs, "Emulator", "emu.exe"));
    Assert(hit.Running && hit.LastRan == last[mineExe]);
    Assert(RecentActivity.Caption(true, null, DateTime.Now) == "Running");
    Assert(RecentActivity.Caption(false, DateTime.Now.AddMinutes(-5), DateTime.Now) == "Ran 5 min ago");
    Assert(RecentActivity.Caption(false, DateTime.Now.AddDays(-40), DateTime.Now) is null);
    var named = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase) { ["Brave"] = DateTime.Now.AddDays(-2), [@"E:\Other\mine.exe"] = DateTime.Now.AddDays(-1) };
    Assert(RecentActivity.Match([], named, new HashSet<string>(), null, @"D:\Apps\brave.exe", null, "Brave Browser").LastRan == named["Brave"]);
    Assert(RecentActivity.Match([], named, new HashSet<string>(), null, @"D:\Mine\mine.exe").LastRan == named[@"E:\Other\mine.exe"]);
    Assert(RecentActivity.Match([], new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase) { [@"E:\Other\setup.exe"] = DateTime.Now }, new HashSet<string>(), null, @"D:\Mine\setup.exe").LastRan is null);
    var blob = new byte[16];
    BitConverter.GetBytes(new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Local).ToFileTime()).CopyTo(blob, 0);
    Assert(RecentActivity.ExecutionTime(blob)?.Date == new DateTime(2026, 10, 20));
    Assert(RecentActivity.ToDosPath(@"\Device\HarddiskVolume4\Apps\app.exe", new Dictionary<string, string> { [@"\Device\HarddiskVolume4"] = @"C:\" }) == @"C:\Apps\app.exe");
    var used = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
    {
        [@"C:\Program Files\7-Zip\7zFM.exe"] = DateTime.Now.AddDays(-1),
        [@"C:\Program Files (x86)\Steam\Steam.exe"] = DateTime.Now.AddDays(-2),
    };
    Assert(RecentActivity.Match([], used, new HashSet<string>(), @"C:\Program Files\7-Zip\", @"C:\Program Files\7-Zip\7zFM.exe", null, "7-Zip 26.04 (x64)").LastRan == used[@"C:\Program Files\7-Zip\7zFM.exe"]);
    Assert(RecentActivity.Match([], used, new HashSet<string>(), null, @"C:\Program Files (x86)\Steam\uninstall.exe", null, "Steam").LastRan == used[@"C:\Program Files (x86)\Steam\Steam.exe"]);
    Assert(RecentActivity.PackageMatches(@"C:\Program Files\WindowsApps\Microsoft.GamingApp_2610.1001.20.0_x64__8wekyb3d8bbwe\XboxPcApp.exe", "Microsoft.GamingApp_8wekyb3d8bbwe"));
});
Check("install folder size skips shared roots and sums a private folder", () => {
    Assert(InstallSize.Measure(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), null, CancellationToken.None) is null);
    string root = Path.Combine(Path.GetTempPath(), "cleanup-size-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "nested"));
    File.WriteAllBytes(Path.Combine(root, "a.bin"), new byte[3]);
    File.WriteAllBytes(Path.Combine(root, "nested", "b.bin"), new byte[5]);
    try { Assert(InstallSize.Measure(root, null, CancellationToken.None) == 8); }
    finally { Directory.Delete(root, recursive: true); }
});
Check("folder scan lists biggest folders and keeps the chosen sort while searching", () => {
    string root = Path.Combine(Path.GetTempPath(), "cleanup-folders-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "big"));
    Directory.CreateDirectory(Path.Combine(root, "small"));
    File.WriteAllBytes(Path.Combine(root, "big", "a.bin"), new byte[50]);
    File.WriteAllBytes(Path.Combine(root, "small", "b.bin"), new byte[10]);
    File.WriteAllBytes(Path.Combine(root, "big", "needle.txt"), new byte[4]);
    try
    {
        FolderScan.Result scan = FolderScan.Read(root, CancellationToken.None);
        Assert(scan.Root.Size == 64);
        Assert(scan.Log.Any(line => line.Contains("files", StringComparison.OrdinalIgnoreCase)));
        IReadOnlyList<FolderScan.Node> biggest = FolderScan.Rows(scan.Root, null, FolderScan.Column.Size, descending: true);
        Assert(biggest[0].Name == "big" && biggest[0].Size == 54);
        Assert(biggest[1].Name == "small" && biggest[1].Size == 10);
        IReadOnlyList<FolderScan.Node> smallest = FolderScan.Rows(scan.Root, null, FolderScan.Column.Size, descending: false);
        Assert(smallest[0].Name == "small" && smallest[1].Name == "big");
        IReadOnlyList<FolderScan.Node> byName = FolderScan.Rows(scan.Root, null, FolderScan.Column.Name, descending: false);
        Assert(byName[0].Name == "big" && byName[1].Name == "small");
        IReadOnlyList<FolderScan.Node> found = FolderScan.Rows(scan.Root, "NEEDLE", FolderScan.Column.Name, descending: false);
        Assert(found.Count == 1 && found[0].Name == "needle.txt" && found[0].Size == 4 && !found[0].IsFolder);
        Assert(FolderScan.Rows(biggest[0], "b.bin", FolderScan.Column.Size, descending: true).Count == 0);
        FolderScan.Result missing = FolderScan.Read(Path.Combine(root, "missing"), CancellationToken.None);
        Assert(missing.Skipped == 1);
        Assert(missing.Log.Any(line => line.Contains("missing", StringComparison.OrdinalIgnoreCase)));
    }
    finally { Directory.Delete(root, recursive: true); }
});
Check("a folder shows as soon as it is measured and size sort keeps the largest on top", () => {
    string root = Path.Combine(Path.GetTempPath(), "cleanup-folders-live-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "big"));
    Directory.CreateDirectory(Path.Combine(root, "small"));
    File.WriteAllBytes(Path.Combine(root, "big", "a.bin"), new byte[50]);
    File.WriteAllBytes(Path.Combine(root, "small", "b.bin"), new byte[10]);
    var shown = new FolderScan.Node { Name = "device", IsFolder = true };
    try
    {
        int updates = 0;
        FolderScan.Result scan = FolderScan.ReadStreaming(root, CancellationToken.None, child =>
        {
            Assert(child.IsFolder);
            Assert(child.Name == "big" ? child.Size == 50 : child.Name == "small" && child.Size == 10);
            shown.Children.Add(child);
            updates++;
            IReadOnlyList<FolderScan.Node> rows = FolderScan.Rows(shown, null, FolderScan.Column.Size, descending: true);
            Assert(rows[0].Size == rows.Max(node => node.Size));
            if (rows.Count == 2)
            {
                Assert(rows[0].Name == "big" && rows[1].Name == "small");
            }
        });
        Assert(updates == 2);
        Assert(scan.Root.Size == 60);
    }
    finally { Directory.Delete(root, recursive: true); }
});
Check("each folder is reported when its own size is finished", () => {
    string root = Path.Combine(Path.GetTempPath(), "cleanup-folders-one-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "big", "nested"));
    Directory.CreateDirectory(Path.Combine(root, "small"));
    File.WriteAllBytes(Path.Combine(root, "big", "a.bin"), new byte[50]);
    File.WriteAllBytes(Path.Combine(root, "big", "nested", "c.bin"), new byte[7]);
    File.WriteAllBytes(Path.Combine(root, "small", "b.bin"), new byte[10]);
    var seen = new List<FolderScan.Node>();
    try
    {
        FolderScan.Result scan = FolderScan.Read(root, CancellationToken.None, onFolder: seen.Add);
        int nested = seen.FindIndex(node => node.Name == "nested");
        int big = seen.FindIndex(node => node.Name == "big");
        int small = seen.FindIndex(node => node.Name == "small");
        Assert(nested >= 0 && big > nested && small >= 0);
        Assert(seen[nested].Size == 7);
        Assert(seen[big].Size == 57);
        Assert(seen[small].Size == 10);
        Assert(scan.Root.Size == 67);
        var search = FolderScan.Find(seen, null, ".bin", FolderScan.Column.Size, true, 2, CancellationToken.None);
        Assert(search.Total == 3 && search.Nodes.Select(node => node.Name).SequenceEqual(["a.bin", "b.bin"]));
        var byPath = FolderScan.Find(seen, null, "BIG/nested/c.bin", FolderScan.Column.Path, false, 2, CancellationToken.None);
        Assert(byPath.Total == 1 && byPath.Nodes[0].FullPath == Path.Combine(root, "big", "nested", "c.bin"));
        var partial = FolderScan.Find(seen.Take(nested + 1).ToArray(), null, ".bin", FolderScan.Column.Size, true, 10, CancellationToken.None);
        Assert(partial.Nodes.Any(node => node.Name == "c.bin") && partial.Nodes.All(node => node.Name != "a.bin"));
        Expect<OperationCanceledException>(() =>
            FolderScan.Find(seen, null, ".bin", FolderScan.Column.Size, true, 2, new CancellationToken(true)));
    }
    finally { Directory.Delete(root, recursive: true); }
});
Check("folder scan leaves out folders Windows needs to run", () => {
    Assert(FolderScan.IsProtectedSystem(@"C:\Windows"));
    Assert(FolderScan.IsProtectedSystem(@"C:\Windows\System32\ntoskrnl.exe"));
    Assert(FolderScan.IsProtectedSystem(@"C:\System Volume Information\tracking.log"));
    Assert(FolderScan.IsProtectedSystem(@"C:\$Recycle.Bin\S-1-5-21"));
    Assert(FolderScan.IsProtectedSystem(@"C:\Recovery"));
    Assert(FolderScan.IsProtectedSystem(@"C:\pagefile.sys"));
    Assert(FolderScan.IsProtectedSystem(@"C:\hiberfil.sys"));
    Assert(FolderScan.IsProtectedSystem(@"C:\swapfile.sys"));
    Assert(FolderScan.IsProtectedSystem(@"C:\Program Files\WindowsApps\Microsoft.Windows.Shell"));
    Assert(FolderScan.IsProtectedSystem(@"C:\Program Files\Windows Defender\MsMpEng.exe"));
    Assert(FolderScan.IsProtectedSystem(@"C:\Program Files (x86)\Windows NT\Accessories"));
    Assert(!FolderScan.IsProtectedSystem(@"C:\Users\me\Documents"));
    Assert(!FolderScan.IsProtectedSystem(@"C:\Program Files\Steam"));
    Assert(!FolderScan.IsProtectedSystem(@"D:\Games\Windows"));
});
Check("NTFS records preserve sizes, hard-link paths, and directory exclusions", NtfsFixtures.BuildsTheExpectedFolderTree);
Check("NTFS reads signed data runs and rejects torn records", NtfsFixtures.ValidatesDataRunsAndRecordFixups);
Check("PS3 metadata uses the application version and keeps the title", () =>
{
    string path = Path.Combine(Path.GetTempPath(), $"cleanup-param-{Guid.NewGuid():N}.sfo");
    try
    {
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            byte[] keys = "TITLE\0VERSION\0APP_VER\0"u8.ToArray();
            byte[] values = "Fixture title\0"u8.ToArray();
            writer.Write("\0PSF"u8);
            writer.Write(0x0101u);
            writer.Write(68u);
            writer.Write(68u + (uint)keys.Length);
            writer.Write(3u);
            foreach ((ushort offset, uint length, uint field) in new (ushort, uint, uint)[]
            {
                (0, (uint)values.Length, 0), (6, 6, (uint)values.Length), (14, 6, (uint)values.Length + 6),
            })
            {
                writer.Write(offset);
                writer.Write((ushort)0x0204);
                writer.Write(length);
                writer.Write(length);
                writer.Write(field);
            }
            writer.Write(keys);
            writer.Write(values);
            writer.Write("01.00\0"u8);
            writer.Write("02.50\0"u8);
        }
        Assert(ParamSfo.Read(path) is { Title: "Fixture title", Version: "02.50" });
    }
    finally { File.Delete(path); }
});
Check("media library scanner finds nested photos/videos across subfolders and ignores shortcuts", () =>
{
    string root = Path.Combine(Path.GetTempPath(), $"cleanup-media-scan-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(root, "Camera Roll"));
    Directory.CreateDirectory(Path.Combine(root, "2024", "06 - June"));
    File.WriteAllText(Path.Combine(root, "desktop.ini"), "[.ShellClassInfo]");
    File.WriteAllText(Path.Combine(root, "shortcut.lnk"), "lnk");
    File.WriteAllBytes(Path.Combine(root, "Camera Roll", "trip.jpg"), new byte[120]);
    File.WriteAllBytes(Path.Combine(root, "2024", "06 - June", "sunset.png"), new byte[240]);
    File.WriteAllBytes(Path.Combine(root, "Camera Roll", "clip.mp4"), new byte[500]);
    try
    {
        var shallow = MediaLibraryScanner.Scan(root, "photos", includeSubfolders: false, CancellationToken.None);
        Assert(shallow.Items.Length == 0 && shallow.DirectSubfolderCount == 2);

        var photos = MediaLibraryScanner.Scan(root, "photos", includeSubfolders: true, CancellationToken.None);
        Assert(photos.Items.Length == 2);
        Assert(photos.Folders.Length == 2);
        Assert(photos.Items.All(i => !i.IsVideo));

        var videos = MediaLibraryScanner.Scan(root, "videos", includeSubfolders: true, CancellationToken.None);
        Assert(videos.Items.Length == 1 && videos.Items[0].IsVideo && videos.Items[0].FileName == "clip.mp4");

        var mixed = MediaLibraryScanner.Scan(root, "photosAndVideos", includeSubfolders: true, CancellationToken.None);
        Assert(mixed.Items.Length == 3);
    }
    finally { Directory.Delete(root, recursive: true); }
});
Check("disk usage analysis computes largest files, file types, and squarified treemap tiles", () =>
{
    string root = Path.Combine(Path.GetTempPath(), $"cleanup-disk-analysis-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(root, "Videos"));
    Directory.CreateDirectory(Path.Combine(root, "Docs"));
    File.WriteAllBytes(Path.Combine(root, "Videos", "movie.mp4"), new byte[4000]);
    File.WriteAllBytes(Path.Combine(root, "Videos", "clip.mp4"), new byte[1000]);
    File.WriteAllBytes(Path.Combine(root, "Docs", "notes.pdf"), new byte[500]);
    try
    {
        FolderScan.Result scan = FolderScan.Read(root, CancellationToken.None);
        var largest = DiskUsageAnalysis.FindLargestFiles([scan.Root], "", null, 10, CancellationToken.None);
        Assert(largest.Total == 3 && largest.Nodes[0].Name == "movie.mp4" && largest.Nodes[1].Name == "clip.mp4");

        var mp4Only = DiskUsageAnalysis.FindLargestFiles([scan.Root], "", ".mp4", 10, CancellationToken.None);
        Assert(mp4Only.Total == 2 && mp4Only.Nodes.All(n => n.Name.EndsWith(".mp4")));

        var types = DiskUsageAnalysis.SummarizeFileTypes([scan.Root], "", CancellationToken.None);
        Assert(types.Length == 2 && types[0].Extension == ".mp4" && types[0].FileCount == 2 && types[0].TotalBytes == 5000);

        var inputs = scan.Root.Children.Select(n => new DiskUsageAnalysis.TreemapInput(n.Name, n.FullPath, n.Size, n.IsFolder, 0xFF3B82F6, n)).ToArray();
        var tiles = DiskUsageAnalysis.ComputeTreemap(inputs, 800, 200);
        Assert(tiles.Length == 2);
        double totalArea = tiles.Sum(t => t.Width * t.Height);
        Assert(Math.Abs(totalArea - 800 * 200) < 1.0);
        Assert(tiles.All(t => t.Width > 0 && t.Height > 0));
    }
    finally { Directory.Delete(root, recursive: true); }
});
Check("the disk analyzer never skips the Recycle Bin silently", () =>
{
    Assert((DiskUsageAnalysis.RecycleFlags & 0x4040) == 0x4040); // FOF_ALLOWUNDO | FOF_WANTNUKEWARNING
    Assert(DiskUsageAnalysis.HasRecycleBin(Path.Combine(Environment.SystemDirectory, "fixture.bin")));
    Assert(!DiskUsageAnalysis.HasRecycleBin(@"\\localhost\share\fixture.bin"));
});
Check("the welcome tour opens on first launch only, never in automated runs, and can be forced", () => {
    Assert(OnboardingLaunch.ShouldShow(["Cleanup.exe"], completed: false));
    Assert(!OnboardingLaunch.ShouldShow(["Cleanup.exe"], completed: true));
    foreach (string[] automated in (string[][])[
        ["Cleanup.exe", "--selftest", "--report", "r.json", "--fixture-dir", "f"],
        ["Cleanup.exe", "--ui-smoke", "--report", "r.json", "--local-app-data-root", "p", "--fixture-dir", "f"],
        ["Cleanup.exe", "--performance-audit"],
        ["Cleanup.exe", "--PERFORMANCE-AUDIT", "--local-app-data-root", "p"],
        ["Cleanup.exe", "--local-app-data-root", "p"]])
        Assert(!OnboardingLaunch.ShouldShow(automated, completed: false));
    Assert(OnboardingLaunch.ShouldShow(["Cleanup.exe", "--performance-audit", "--local-app-data-root", "p", "--show-onboarding"], completed: true));
    Assert(!OnboardingLaunch.ShouldShow(["Cleanup.exe", "--no-onboarding"], completed: false));
    Assert(!OnboardingLaunch.ShouldShow(["Cleanup.exe", "--no-onboarding", "--show-onboarding"], completed: false));
});
Console.WriteLine($"{passed} managed regression checks passed.");
