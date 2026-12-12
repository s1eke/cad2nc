using Cad2Nc.Application;
using Cad2Nc.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using QRCoder;
using Windows.Storage.Streams;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App;

/// <summary>60×40 mm thermal-label visual shared by preview and PrintDocument.</summary>
internal sealed record BoardLabelPage(Grid Root, Image Qr, int Modules)
{
    // 60×40 mm at 96 DIP/in = 226.77 × 151.18 DIP.
    // Border (2) + Padding (10) leaves 214.77 × 139.18 DIP inner area.
    // With two 3-DIP gutters, the diagram has 54.77 DIPs between text and QR.
    private const double WidthDip = BoardLabelLayout.LabelWidth;
    private const double HeightDip = BoardLabelLayout.LabelHeight;
    private const double IdentityColumnWidth = 66;
    private const double QrColumnWidth = BoardLabelLayout.QrColumnWidth;
    private const double DiagramWidth = 54;
    private const double DiagramHeight = 102;

    // The screen preview has its own visual. The print document creates a separate
    // 60 × 40 mm page for each board using the printer's imageable area and DPI.
    public Viewbox CreatePreview()
    {
        var preview = new Viewbox
        {
            Child = Root,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 2 * WidthDip,
            MaxHeight = 2 * HeightDip,
            Stretch = Stretch.Uniform
        };
        preview.SizeChanged += (_, args) =>
        {
            var size = args.NewSize;
            if (size.Width <= 0 || size.Height <= 0) return;
            var dpi = (uint)Math.Round(96 * (preview.XamlRoot?.RasterizationScale ?? 1));
            var layout = new BoardLabelLayout(0, 0, size.Width, size.Height);
            Qr.Width = Qr.Height = layout.QrSide(Modules, dpi, dpi);
        };
        return preview;
    }

    public static async Task<BoardLabelPage> CreateAsync(BoardLabelInfo label)
    {
        var blackBrush = new SolidColorBrush(Colors.Black);
        var root = new Grid
        {
            Width = WidthDip,
            Height = HeightDip,
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = blackBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5)
        };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(19) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new TextBlock
        {
            Text = "CAD2NC · 订单标签",
            FontSize = 8,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = blackBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        root.Children.Add(header);

        var middle = new Grid { ColumnSpacing = 3 };
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IdentityColumnWidth) });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(QrColumnWidth) });

        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        identity.Children.Add(new TextBlock
        {
            Text = $"订单：{Trim(label.OrderName, 14)}",
            FontSize = 7,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = blackBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        identity.Children.Add(new TextBlock
        {
            Text = $"板号 {label.BoardId}",
            FontSize = BoardIdFontSize(label.BoardId),
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = blackBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        identity.Children.Add(new TextBlock
        {
            Text = $"第 {label.Index:00} 块 / 共 {label.Total:00} 块",
            FontSize = 6.5,
            Foreground = blackBrush,
            TextWrapping = TextWrapping.Wrap
        });
        identity.Children.Add(new TextBlock
        {
            Text = $"板材 {label.BoardWidth:0.#}×{label.BoardHeight:0.#} mm",
            Margin = new Thickness(0, 2, 0, 0),
            FontSize = 5.8,
            Foreground = blackBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        identity.Children.Add(new TextBlock
        {
            Text = "● 定位点见轮廓图",
            FontSize = 5.8,
            Foreground = blackBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(identity, 0);
        middle.Children.Add(identity);

        var diagram = new Canvas
        {
            Width = DiagramWidth,
            Height = DiagramHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(255, 248, 249, 250)),
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, DiagramWidth, DiagramHeight) }
        };
        DrawDiagram(diagram, label, blackBrush);
        Grid.SetColumn(diagram, 1);
        middle.Children.Add(diagram);

        var qrPanel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var (source, modules) = await CreateQrImageAsync(label.QrPayload);
        var qrImage = new Image
        {
            Source = source, Width = QrColumnWidth, Height = QrColumnWidth,
            UseLayoutRounding = false, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center
        };
        qrPanel.Children.Add(qrImage);
        qrPanel.Children.Add(new TextBlock
        {
            Text = "扫码核对订单",
            FontSize = 5.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = blackBrush
        });
        Grid.SetColumn(qrPanel, 2);
        middle.Children.Add(qrPanel);
        Grid.SetRow(middle, 1);
        root.Children.Add(middle);
        return new BoardLabelPage(root, qrImage, modules);
    }

    private static double BoardIdFontSize(string boardId) => boardId.Length switch
    {
        <= 2 => 14,
        <= 4 => 12,
        <= 6 => 10,
        _ => 8.5
    };

    private static void DrawDiagram(Canvas canvas, BoardLabelInfo label, SolidColorBrush blackBrush)
    {
        var bounds = label.BoardBounds;
        var width = Math.Max(1e-6, bounds.Width);
        var height = Math.Max(1e-6, bounds.Height);
        const double margin = 3;
        var scale = Math.Min((canvas.Width - margin * 2) / width, (canvas.Height - margin * 2) / height);
        var drawWidth = width * scale;
        var drawHeight = height * scale;
        var offsetX = (canvas.Width - drawWidth) / 2;
        var offsetY = (canvas.Height - drawHeight) / 2;

        foreach (var path in label.Paths)
        {
            if (path.Points.Length < 2) continue;
            var geometry = new PathGeometry();
            var figure = new PathFigure { IsClosed = true, IsFilled = false };
            figure.StartPoint = ToPoint(path.Points[0]);
            var segment = new PolyLineSegment();
            foreach (var point in path.Points.Skip(1)) segment.Points.Add(ToPoint(point));
            figure.Segments.Add(segment);
            geometry.Figures.Add(figure);
            canvas.Children.Add(new XamlPath
            {
                Data = geometry,
                Stroke = blackBrush,
                StrokeThickness = path.IsStock ? 1.3 : path.IsHighlighted ? 1.8 : .7,
                Opacity = path.IsStock || path.IsHighlighted ? 1 : .38
            });
        }

        // Mark the physical orientation point without adding machining jargon.
        var originX = offsetX + (label.Origin.X - bounds.MinX) * scale;
        var originY = offsetY + (bounds.MaxY - label.Origin.Y) * scale;
        var marker = new Ellipse
        {
            Width = 4,
            Height = 4,
            Fill = blackBrush
        };
        Canvas.SetLeft(marker, Math.Clamp(originX - 2, 0, canvas.Width - 4));
        Canvas.SetTop(marker, Math.Clamp(originY - 2, 0, canvas.Height - 4));
        canvas.Children.Add(marker);

        Windows.Foundation.Point ToPoint(Point2 point) => new(
            offsetX + (point.X - bounds.MinX) * scale,
            offsetY + (bounds.MaxY - point.Y) * scale);
    }

    private static async Task<(BitmapImage Image, int Modules)> CreateQrImageAsync(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new PngByteQRCode(data);
        var bytes = qrCode.GetGraphic(5, drawQuietZones: true);
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
        await writer.FlushAsync();
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return (image, data.ModuleMatrix.Count);
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..Math.Max(0, max - 1)] + "…";
}
