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
    [ThreadStatic]
    private static SolidColorBrush? s_magentaBrush;
    [ThreadStatic]
    private static SolidColorBrush? s_yellowBrush;
    [ThreadStatic]
    private static SolidColorBrush? s_mintBrush;

    public TriColorStrip()
    {
        Height = 3;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddSegment(0, s_magentaBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x00, 0xF0)));
        AddSegment(1, s_yellowBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFA, 0x00)));
        AddSegment(2, s_mintBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0x00, 0xFF, 0xA2)));
    }

    private void AddSegment(int column, SolidColorBrush fill)
    {
        var rect = new Rectangle
        {
            Fill = fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        SetColumn(rect, column);
        Children.Add(rect);
    }
}
