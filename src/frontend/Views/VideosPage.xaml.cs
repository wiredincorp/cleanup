using Microsoft.UI.Xaml.Controls;

namespace Cleanup.Views;

/// <summary>Sorts videos into date folders. A sub-section of Organize; see <see cref="MediaSortView"/>.</summary>
public sealed partial class VideosPage : Page
{
    public VideosPage()
    {
        InitializeComponent();
    }

    internal Task OpenFolderFromScanAsync(string path) => Preview.OpenFolderFromScanAsync(path);
}
