using Cleanup.Services;
using Cleanup.Views;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Cleanup.ViewModels;

public sealed class FolderRowViewModel
{
    internal FolderRowViewModel(FolderScan.Node node, ulong parentTotalBytes = 0)
    {
        Node = node;
        Percent = parentTotalBytes > 0 ? Math.Clamp(node.Size * 100.0 / parentTotalBytes, 0, 100) : 0;
        uint color = DiskUsageAnalysis.FolderColor(node);
        AccentBrush = new SolidColorBrush(Color.FromArgb(
            (byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color));
    }

    internal FolderScan.Node Node { get; }
    public string Name => Node.Name;
    public string Path => Node.FullPath;
    public bool IsFolder => Node.IsFolder;
    public string Glyph => Node.IsFolder ? "\uE8B7" : "\uE8A5";
    public string SizeText => Ui.Size(Node.Size);
    public string AllocatedText => Node.Allocated is ulong bytes ? Ui.Size(bytes) : "Unknown";
    public double Percent { get; }
    public string PercentText => Percent >= 0.1 ? $"{Percent:0.0}%" : Percent > 0 ? "<0.1%" : "0%";
    public string DetailText => Node.IsFolder
        ? $"{Node.Children.Count:N0} {(Node.Children.Count == 1 ? "item" : "items")}"
        : (System.IO.Path.GetExtension(Node.Name) is { Length: > 0 } ext ? ext.TrimStart('.').ToUpperInvariant() : "File");
    public SolidColorBrush AccentBrush { get; }
}

public sealed class FileTypeRowViewModel
{
    internal FileTypeRowViewModel(DiskUsageAnalysis.FileTypeSummary summary)
    {
        Summary = summary;
        uint color = summary.ColorArgb;
        ColorBrush = new SolidColorBrush(Color.FromArgb(
            (byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color));
    }

    internal DiskUsageAnalysis.FileTypeSummary Summary { get; }
    public string Extension => Summary.Extension;
    public string Category => Summary.Category;
    public string FileCountText => $"{Summary.FileCount:N0}";
    public string SizeText => Ui.Size(Summary.TotalBytes);
    public double Percent => Summary.Percent;
    public string PercentText => Summary.Percent >= 0.1 ? $"{Summary.Percent:0.0}%" : "<0.1%";
    public SolidColorBrush ColorBrush { get; }
}
