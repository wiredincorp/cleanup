using System.Text;

namespace Cleanup.Services;

/// <summary>Reads metadata from the PS3 PARAM.SFO file that describes an installed game.</summary>
internal static class ParamSfo
{
    internal sealed record Metadata(string? Title, string? Version);

    public static Metadata? Read(string path)
    {
        try
        {
            byte[] data = BoundedMetadata.ReadBytes(path, 256 * 1024);
            if (data.Length < 20 || data[0] != 0 || data[1] != (byte)'P' || data[2] != (byte)'S' || data[3] != (byte)'F')
            {
                return null;
            }
            long keyTable = BitConverter.ToUInt32(data, 8);
            long dataTable = BitConverter.ToUInt32(data, 12);
            uint entries = BitConverter.ToUInt32(data, 16);
            if (keyTable < 20 + entries * 16L || dataTable < keyTable || dataTable > data.Length) return null;
            string? title = null;
            string? appVersion = null;
            string? version = null;
            for (int i = 0; i < entries && 20 + i * 16 + 16 <= data.Length; i++)
            {
                int entry = 20 + i * 16;
                if (BitConverter.ToUInt16(data, entry + 2) is not (0x0004 or 0x0204)) continue;
                string key = ReadKey(data, keyTable + BitConverter.ToUInt16(data, entry), dataTable);
                if (key is not ("TITLE" or "APP_VER" or "VERSION")) continue;

                long start = dataTable + BitConverter.ToUInt32(data, entry + 12);
                long length = BitConverter.ToUInt32(data, entry + 4);
                if (length == 0 || start + length > data.Length) continue;
                string text = Encoding.UTF8.GetString(data, (int)start, (int)length).Trim('\0', ' ');
                if (text.Length == 0) continue;
                if (key == "TITLE") title = text;
                else if (key == "APP_VER") appVersion = text;
                else version = text;
            }
            return new Metadata(title, appVersion ?? version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A damaged file simply has no readable title; the folder name is used instead.
        }
        return null;
    }

    private static string ReadKey(byte[] data, long offset, long limit)
    {
        if (offset >= limit) return "";
        int end = (int)offset;
        while (end < limit && end - offset < 16 && data[end] != 0) end++;
        return end < limit && data[end] == 0 ? Encoding.ASCII.GetString(data, (int)offset, end - (int)offset) : "";
    }
}
