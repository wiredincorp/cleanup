using Microsoft.UI.Xaml.Controls;

namespace Cleanup.Views;

/// <summary>Sorts photos into date folders. A sub-section of Organize; see <see cref="MediaSortView"/>.</summary>
public sealed partial class PhotosPage : Page
{
    public PhotosPage()
    {
        InitializeComponent();
    }

    internal Task OpenFolderFromScanAsync(string path) => Preview.OpenFolderFromScanAsync(path);
}
