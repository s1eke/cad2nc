using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Endfield signature 3-segment tri-color registration bar (#FF00F0 | #FFFA00 | #00FFA2).
/// </summary>
public sealed class TriColorStrip : Grid
{
    public TriColorStrip()
    {
        Height = 3;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddSegment(0, Color.FromArgb(0xFF, 0xFF, 0x00, 0xF0));
        AddSegment(1, Color.FromArgb(0xFF, 0xFF, 0xFA, 0x00));
        AddSegment(2, Color.FromArgb(0xFF, 0x00, 0xFF, 0xA2));
    }

    private void AddSegment(int column, Color color)
    {
        var rect = new Rectangle
        {
            Fill = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        SetColumn(rect, column);
        Children.Add(rect);
    }
}
