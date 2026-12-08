using Cleanup.Services;
using Cleanup.Views;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Cleanup.Controls;

/// <summary>
/// Interactive WizTree-style squarified treemap visualization.
/// Click any block to select it; double-click a folder block to drill into it.
/// </summary>
public sealed class DiskTreemap : Grid
{
    private readonly Canvas _canvas = new();
    private readonly TextBlock _emptyLabel = new()
    {
        Text = "Scan a drive or folder to visualize disk space.",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Opacity = 0.65,
    };

    private IReadOnlyList<DiskUsageAnalysis.TreemapInput> _items = [];
    private string? _selectedPath;
    private readonly Dictionary<string, Border> _bordersByPath = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<DiskUsageAnalysis.TreemapInput>? TileClicked;
    internal event Action<DiskUsageAnalysis.TreemapInput>? TileDoubleClicked;

    public DiskTreemap()
    {
        Children.Add(_canvas);
        Children.Add(_emptyLabel);
        SizeChanged += (_, _) => Render();
    }

    internal void SetItems(IReadOnlyList<DiskUsageAnalysis.TreemapInput> items, string? selectedPath = null)
    {
        _items = items;
        _selectedPath = selectedPath;
        Render();
    }

    internal void HighlightPath(string? path)
    {
        if (_selectedPath is not null && _bordersByPath.TryGetValue(_selectedPath, out Border? previous))
            previous.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00));

        _selectedPath = path;
        if (_selectedPath is not null && _bordersByPath.TryGetValue(_selectedPath, out Border? current))
            current.BorderBrush = new SolidColorBrush(Colors.White);
    }

    private void Render()
    {
        _canvas.Children.Clear();
        _bordersByPath.Clear();

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 12 || h < 12 || _items.Count == 0)
        {
            _emptyLabel.Visibility = Visibility.Visible;
            return;
        }

        _emptyLabel.Visibility = Visibility.Collapsed;
        DiskUsageAnalysis.TreemapTile[] tiles = DiskUsageAnalysis.ComputeTreemap(_items, w, h, maxTiles: 75);

        foreach (DiskUsageAnalysis.TreemapTile tile in tiles)
        {
            double drawW = Math.Max(1, tile.Width - 2);
            double drawH = Math.Max(1, tile.Height - 2);
            Color baseColor = FromArgb(tile.Item.ColorArgb);
            bool selected = !string.IsNullOrEmpty(_selectedPath)
                && string.Equals(_selectedPath, tile.Item.FullPath, StringComparison.OrdinalIgnoreCase);

            var border = new Border
            {
                Width = drawW,
                Height = drawH,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, baseColor.R, baseColor.G, baseColor.B)),
                BorderBrush = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Padding = new Thickness(6, 4, 6, 4),
            };

            if (drawW >= 62 && drawH >= 28)
            {
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Spacing = 0 };
                stack.Children.Add(new TextBlock
                {
                    Text = tile.Item.Label,
                    FontSize = drawW >= 120 && drawH >= 46 ? 12 : 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                });
                if (drawH >= 42)
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = $"{Ui.Size(tile.Item.SizeBytes)} · {tile.Percent:0.#}%",
                        FontSize = 10,
                        Foreground = new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.NoWrap,
                    });
                }
                border.Child = stack;
            }

            string tip = string.IsNullOrEmpty(tile.Item.FullPath)
                ? $"{tile.Item.Label}\n{Ui.Size(tile.Item.SizeBytes)} ({tile.Percent:0.0}%)"
                : $"{tile.Item.Label}\n{tile.Item.FullPath}\n{Ui.Size(tile.Item.SizeBytes)} ({tile.Percent:0.0}%)"
                    + (tile.Item.IsFolder ? "\nDouble-click to open folder" : "");
            ToolTipService.SetToolTip(border, tip);

            DiskUsageAnalysis.TreemapInput captured = tile.Item;
            border.PointerEntered += (_, _) =>
            {
                border.Background = new SolidColorBrush(Color.FromArgb(0xEE, baseColor.R, baseColor.G, baseColor.B));
            };
            border.PointerExited += (_, _) =>
            {
                border.Background = new SolidColorBrush(Color.FromArgb(0xCC, baseColor.R, baseColor.G, baseColor.B));
            };
            border.Tapped += (_, _) =>
            {
                if (!string.IsNullOrEmpty(captured.FullPath))
                    HighlightPath(captured.FullPath);
                TileClicked?.Invoke(captured);
            };
            border.DoubleTapped += (_, _) => TileDoubleClicked?.Invoke(captured);

            Canvas.SetLeft(border, tile.X + 1);
            Canvas.SetTop(border, tile.Y + 1);
            _canvas.Children.Add(border);

            if (!string.IsNullOrEmpty(tile.Item.FullPath))
                _bordersByPath[tile.Item.FullPath] = border;
        }
    }

    private static Color FromArgb(uint argb) => Color.FromArgb(
        (byte)(argb >> 24),
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);
}
