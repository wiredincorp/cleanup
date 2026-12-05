using Cleanup.Services;
using Cleanup.Views;

namespace Cleanup.ViewModels;

public sealed class FolderRowViewModel
{
    internal FolderRowViewModel(FolderScan.Node node) => Node = node;

    internal FolderScan.Node Node { get; }
    public string Name => Node.Name;
    public string Path => Node.FullPath;
    public string SizeText => Ui.Size(Node.Size);
    public string AllocatedText => Node.Allocated is ulong bytes ? Ui.Size(bytes) : "Unknown";
}
