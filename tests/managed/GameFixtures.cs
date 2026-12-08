using System.Buffers.Binary;
using System.Text;
using Cleanup.Services;

internal static class GameFixtures
{
    public static void CheckEmulators() => InTemporaryFolder(root =>
    {
        string image = Path.Combine(root, "Untitled.iso");
        var gamecube = new byte[128];
        "GALE01"u8.CopyTo(gamecube);
        BinaryPrimitives.WriteUInt32BigEndian(gamecube.AsSpan(0x1c), 0xc2339f3d);
        "Super Smash Bros. Melee"u8.CopyTo(gamecube.AsSpan(0x20));
        File.WriteAllBytes(image, gamecube);
        Require(EmulatorMetadata.ReadDisc(image) is { Emulator: "Dolphin", Platform: "GameCube",
            Id: "GALE01", Region: "North America", Title: "Super Smash Bros. Melee" });

        string compressed = Path.Combine(root, "Untitled.rvz");
        var rvz = new byte[0x58 + gamecube.Length];
        "RVZ\u0001"u8.CopyTo(rvz);
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(12), 220);
        gamecube.CopyTo(rvz, 0x58);
        File.WriteAllBytes(compressed, rvz);
        Require(EmulatorMetadata.ReadDisc(compressed)?.Id == "GALE01");

        File.WriteAllBytes(image, PlayStationImage(2048, 0, "BOOT2 = cdrom0:\\SLUS_200.02;1"));
        Require(EmulatorMetadata.ReadDisc(image) is { Emulator: "PCSX2", Id: "SLUS-20002", Region: "North America" });

        string cue = Path.Combine(root, "Unknown.cue");
        File.WriteAllText(cue, "FILE \"Unknown.bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00");
        File.WriteAllBytes(Path.Combine(root, "Unknown.bin"), PlayStationImage(2352, 24, "BOOT = cdrom:\\SLPS_030.86;1"));
        Require(EmulatorMetadata.ReadDisc(cue) is { Emulator: "DuckStation", Id: "SLPS-03086", Region: "Japan" });

        string database = Path.Combine(root, "GameIndex.yaml");
        File.WriteAllText(database, "SLUS-20002:\n    name: \"Ridge Racer V\"\n    region: \"NTSC-U\"\n    other:\n      name: Unrelated\n");
        var catalog = EmulatorMetadata.ReadCatalog(database, CancellationToken.None);
        Require(catalog["SLUS-20002"] is { Name: "Ridge Racer V", Region: "NTSC-U" });
        Require(EmulatorMetadata.SerialInFileName("Ridge Racer [SLUS-20002].chd", catalog) == "SLUS-20002");
        Require(EmulatorMetadata.SerialInFileName("Unrelated [SLUS-29999].chd", catalog) is null);
        string cover = Path.Combine(root, "SLUS-20002.jpg");
        File.WriteAllBytes(cover, [0]);
        File.WriteAllBytes(Path.Combine(root, "Ridge Racer V.png"), [0]);
        Require(EmulatorMetadata.FindCover([root], "SLUS-20002", "Ridge Racer V") == cover);
    });

    public static void CheckGog() => InTemporaryFolder(root =>
    {
        string game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        string executable = Path.Combine(game, "game.exe");
        File.WriteAllBytes(executable, [0]);
        File.WriteAllBytes(Path.Combine(root, "outside.exe"), [0]);
        string manifest = Path.Combine(game, "goggame-123.info");
        File.WriteAllText(manifest, """
            {"name":"A GOG game","gameId":"123","rootGameId":"123","version":"2.0","playTasks":[
                {"type":"FileTask","path":"..\\outside.exe","isPrimary":true},
                {"type":"FileTask","path":"game.exe","arguments":"-fullscreen","isPrimary":true}]}
            """);
        Require(GameInstallMetadata.ReadGog(game, "123") is { Name: "A GOG game", Version: "2.0", Arguments: "-fullscreen" } installed
            && installed.Executable == executable);
        File.WriteAllText(manifest, """{"name":"A DLC","gameId":"123","rootGameId":"456"}""");
        Require(GameInstallMetadata.ReadGog(game, "123") is null);
    });

    public static void CheckXbox() => InTemporaryFolder(root =>
    {
        string library = Directory.CreateDirectory(Path.Combine(root, "XboxGames")).FullName;
        string content = Directory.CreateDirectory(Path.Combine(library, "A game", "Content")).FullName;
        File.WriteAllBytes(Path.Combine(root, ".GamingRoot"), [.. "RGBX"u8.ToArray(), 1, 0, 0, 0, .. Encoding.Unicode.GetBytes("XboxGames\0")]);
        Require(GameInstallMetadata.ReadXboxRoot(root) == library);
        string manifest = Path.Combine(content, "MicrosoftGame.config");
        string executable = Path.Combine(content, "game.exe");
        File.WriteAllBytes(executable, [0]);
        File.WriteAllText(manifest, """
            <Game configVersion="1"><Identity Name="Example.Game" Version="1.0.0.0" />
              <StoreId>9ABCDEFGHJKL</StoreId><ShellVisuals DefaultDisplayName="Game Name" Square44x44Logo="Logo.png"/>
              <ExecutableList><Executable TargetDeviceFamily="PC" Name="game.exe" Id="Game"/></ExecutableList>
            </Game>
            """);
        File.WriteAllText(Path.Combine(content, "AppxManifest.xml"), """
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="Example.Game"/><Applications><Application Id="RegisteredGame"/></Applications>
            </Package>
            """);
        Require(GameInstallMetadata.ReadXbox(content) is { StoreId: "9ABCDEFGHJKL", ApplicationId: "RegisteredGame", Name: "Game Name" } game
            && game.Executable == executable && game.Logo == Path.Combine(content, "Logo.png"));
        File.WriteAllText(manifest, """<Game><Identity Name="Example.App"/><StoreId>9ABCDEFGHJKL</StoreId></Game>""");
        Require(GameInstallMetadata.ReadXbox(content) is null);
    });

    private static byte[] PlayStationImage(int sector, int payload, string boot)
    {
        byte[] image = new byte[24 * sector];
        Span<byte> volume = image.AsSpan(16 * sector + payload, 2048);
        "\u0001CD001\u0001"u8.CopyTo(volume);
        BinaryPrimitives.WriteUInt32LittleEndian(volume[158..], 20);
        BinaryPrimitives.WriteUInt32LittleEndian(volume[166..], 2048);
        Span<byte> directory = image.AsSpan(20 * sector + payload, 2048);
        directory[0] = 46;
        BinaryPrimitives.WriteUInt32LittleEndian(directory[2..], 21);
        byte[] config = Encoding.ASCII.GetBytes(boot + "\r\n");
        BinaryPrimitives.WriteUInt32LittleEndian(directory[10..], (uint)config.Length);
        directory[32] = 12;
        "SYSTEM.CNF;1"u8.CopyTo(directory[33..]);
        config.CopyTo(image, 21 * sector + payload);
        return image;
    }

    private static void InTemporaryFolder(Action<string> test)
    {
        string path = Directory.CreateTempSubdirectory("cleanup-games-").FullName;
        try { test(path); }
        finally { Directory.Delete(path, recursive: true); }
    }

    private static void Require(bool pass)
    {
        if (!pass) throw new InvalidOperationException("Game metadata did not match the fixture.");
    }
}
