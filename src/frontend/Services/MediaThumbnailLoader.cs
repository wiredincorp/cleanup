using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Cleanup.Services;

/// <summary>
/// Bounded asynchronous thumbnail and photo preview loader.
/// Opens image previews with read/write/delete sharing into memory so no file
/// handle stays locked on disk when the organizer moves files.
/// </summary>
internal static class MediaThumbnailLoader
{
    private static readonly SemaphoreSlim ThumbnailGate = new(6);
    private const long MaxDirectDecodeBytes = 48 * 1024 * 1024;

    public static async Task<ImageSource?> LoadThumbnailAsync(string path, bool isVideo, CancellationToken cancel)
    {
        if (AppClosing.Started || cancel.IsCancellationRequested) return null;
        try
        {
            // A tile scrolled off screen cancels while it waits here.
            await ThumbnailGate.WaitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        try
        {
            if (AppClosing.Started || cancel.IsCancellationRequested) return null;
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            if (AppClosing.Started || cancel.IsCancellationRequested) return null;

            ThumbnailMode mode = isVideo ? ThumbnailMode.VideosView : ThumbnailMode.PicturesView;
            using StorageItemThumbnail? thumb = await file.GetThumbnailAsync(mode, 256, ThumbnailOptions.UseCurrentScale);
            if (thumb is not null && thumb.Size > 0 && !AppClosing.Started && !cancel.IsCancellationRequested)
            {
                var bitmap = new BitmapImage { DecodePixelWidth = 256 };
                await bitmap.SetSourceAsync(thumb);
                return bitmap;
            }

            if (!isVideo && !AppClosing.Started && !cancel.IsCancellationRequested)
            {
                return await LoadDecodedBitmapAsync(path, 256, cancel);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            ThumbnailGate.Release();
        }
    }

    public static async Task<ImageSource?> LoadFullPhotoAsync(string path, CancellationToken cancel)
    {
        if (AppClosing.Started || cancel.IsCancellationRequested) return null;
        try
        {
            return await LoadDecodedBitmapAsync(path, 1920, cancel)
                ?? await LoadThumbnailAsync(path, isVideo: false, cancel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<BitmapImage?> LoadDecodedBitmapAsync(string path, int maxPixelWidth, CancellationToken cancel)
    {
        byte[]? bytes = await Task.Run(() =>
        {
            cancel.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > MaxDirectDecodeBytes) return null;
            byte[] buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }, cancel);

        if (bytes is null || AppClosing.Started || cancel.IsCancellationRequested)
            return null;

        using var memory = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(memory.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        memory.Seek(0);

        if (AppClosing.Started || cancel.IsCancellationRequested)
            return null;

        var bitmap = new BitmapImage { DecodePixelWidth = maxPixelWidth };
        await bitmap.SetSourceAsync(memory);
        return bitmap;
    }
}
