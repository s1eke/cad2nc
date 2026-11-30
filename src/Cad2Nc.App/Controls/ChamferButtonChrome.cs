using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Template host for chamfered wipe buttons that bridges style-defined chamfer size and hover brushes
/// (including live ThemeResource updates) to the shared EfBaseChamferButtonStyle template parts.
/// </summary>
public sealed class ChamferButtonChrome : Grid
{
    public static readonly DependencyProperty CutSizeProperty = DependencyProperty.RegisterAttached(
        "CutSize",
        typeof(double),
        typeof(ChamferButtonChrome),
        new PropertyMetadata(8.0));

    public static readonly DependencyProperty HoverBackgroundProperty = DependencyProperty.RegisterAttached(
        "HoverBackground",
        typeof(Brush),
        typeof(ChamferButtonChrome),
        new PropertyMetadata(null));

    public static readonly DependencyProperty HoverForegroundProperty = DependencyProperty.RegisterAttached(
        "HoverForeground",
        typeof(Brush),
        typeof(ChamferButtonChrome),
        new PropertyMetadata(null));

    public static readonly DependencyProperty HoverBorderBrushProperty = DependencyProperty.RegisterAttached(
        "HoverBorderBrush",
        typeof(Brush),
        typeof(ChamferButtonChrome),
        new PropertyMetadata(null));

    public static readonly DependencyProperty IsHoverActiveProperty = DependencyProperty.Register(
        nameof(IsHoverActive),
        typeof(bool),
        typeof(ChamferButtonChrome),
        new PropertyMetadata(false, OnIsHoverActiveChanged));

    private Button? _owner;
    private ChamferBorder? _chrome;
    private Rectangle? _wipeOverlay;
    private ContentPresenter? _contentPresenter;

    private long _cutSizeToken;
    private long _hoverBgToken;
    private long _hoverFgToken;
    private long _hoverBorderToken;
    private long _fgToken;
    private long _borderToken;

    public static double GetCutSize(DependencyObject obj) => (double)obj.GetValue(CutSizeProperty);
    public static void SetCutSize(DependencyObject obj, double value) => obj.SetValue(CutSizeProperty, value);

    public static Brush? GetHoverBackground(DependencyObject obj) => (Brush?)obj.GetValue(HoverBackgroundProperty);
    public static void SetHoverBackground(DependencyObject obj, Brush? value) => obj.SetValue(HoverBackgroundProperty, value);

    public static Brush? GetHoverForeground(DependencyObject obj) => (Brush?)obj.GetValue(HoverForegroundProperty);
    public static void SetHoverForeground(DependencyObject obj, Brush? value) => obj.SetValue(HoverForegroundProperty, value);

    public static Brush? GetHoverBorderBrush(DependencyObject obj) => (Brush?)obj.GetValue(HoverBorderBrushProperty);
    public static void SetHoverBorderBrush(DependencyObject obj, Brush? value) => obj.SetValue(HoverBorderBrushProperty, value);

    public bool IsHoverActive
    {
        get => (bool)GetValue(IsHoverActiveProperty);
        set => SetValue(IsHoverActiveProperty, value);
    }

    public ChamferButtonChrome()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static void OnIsHoverActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chrome = (ChamferButtonChrome)d;
        if (chrome._owner is null)
            chrome.AttachOwner();
        chrome.SyncVisuals();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachOwner();
        SyncVisuals();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachOwner();
    }

    private void AttachOwner()
    {
        var owner = VisualTreeHelper.GetParent(this) as Button;
        if (ReferenceEquals(owner, _owner))
            return;

        DetachOwner();
        _owner = owner;
        if (_owner is null)
            return;

        _chrome = FindName("Chrome") as ChamferBorder;
        _wipeOverlay = FindName("WipeOverlay") as Rectangle;
        _contentPresenter = FindName("ContentPresenter") as ContentPresenter;

        _cutSizeToken = _owner.RegisterPropertyChangedCallback(CutSizeProperty, OnOwnerPropertyChanged);
        _hoverBgToken = _owner.RegisterPropertyChangedCallback(HoverBackgroundProperty, OnOwnerPropertyChanged);
        _hoverFgToken = _owner.RegisterPropertyChangedCallback(HoverForegroundProperty, OnOwnerPropertyChanged);
        _hoverBorderToken = _owner.RegisterPropertyChangedCallback(HoverBorderBrushProperty, OnOwnerPropertyChanged);
        _fgToken = _owner.RegisterPropertyChangedCallback(Control.ForegroundProperty, OnOwnerPropertyChanged);
        _borderToken = _owner.RegisterPropertyChangedCallback(Control.BorderBrushProperty, OnOwnerPropertyChanged);
    }

    private void DetachOwner()
    {
        if (_owner is null)
            return;

        _owner.UnregisterPropertyChangedCallback(CutSizeProperty, _cutSizeToken);
        _owner.UnregisterPropertyChangedCallback(HoverBackgroundProperty, _hoverBgToken);
        _owner.UnregisterPropertyChangedCallback(HoverForegroundProperty, _hoverFgToken);
        _owner.UnregisterPropertyChangedCallback(HoverBorderBrushProperty, _hoverBorderToken);
        _owner.UnregisterPropertyChangedCallback(Control.ForegroundProperty, _fgToken);
        _owner.UnregisterPropertyChangedCallback(Control.BorderBrushProperty, _borderToken);

        _owner = null;
        _chrome = null;
        _wipeOverlay = null;
        _contentPresenter = null;
    }

    private void OnOwnerPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        SyncVisuals();
    }

    private void SyncVisuals()
    {
        if (_owner is null)
            return;

        var isHover = IsHoverActive;

        if (_chrome is not null)
        {
            _chrome.CutSize = GetCutSize(_owner);
            _chrome.Stroke = isHover
                ? (GetHoverBorderBrush(_owner) ?? _owner.BorderBrush)
                : _owner.BorderBrush;
        }

        if (_wipeOverlay is not null)
            _wipeOverlay.Fill = GetHoverBackground(_owner);

        if (_contentPresenter is not null)
        {
            _contentPresenter.Foreground = isHover
                ? (GetHoverForeground(_owner) ?? _owner.Foreground)
                : _owner.Foreground;
        }
    }
}
