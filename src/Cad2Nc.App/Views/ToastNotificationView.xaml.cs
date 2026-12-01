using System.Diagnostics;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Cad2Nc.App.Views;

public sealed partial class ToastNotificationView : UserControl
{
    private static readonly TimeSpan ShortAutoDismiss = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan LongAutoDismiss = TimeSpan.FromMilliseconds(6000);
    private static readonly TimeSpan CountdownTickInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(140);

    private readonly SeverityPalette _successPalette;
    private readonly SeverityPalette _infoPalette;
    private readonly SeverityPalette _warningPalette;
    private readonly SeverityPalette _errorPalette;

    private readonly Stopwatch _tickStopwatch = new();
    private DispatcherQueueTimer? _countdownTimer;
    private Storyboard? _activeStoryboard;
    private TransientNotice? _currentNotice;
    private TimeSpan _totalDuration;
    private TimeSpan _remainingDuration;
    private long _animationVersion;
    private bool _isPointerOver;
    private bool _isHiding;
    private bool _disposed;

    public ToastNotificationView()
    {
        InitializeComponent();

        _successPalette = new(
            "\uE73E",
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x00, 0xFF, 0xA2)),
            new SolidColorBrush(ColorHelper.FromArgb(0x1F, 0x00, 0xFF, 0xA2)),
            new SolidColorBrush(ColorHelper.FromArgb(0x4D, 0x00, 0xFF, 0xA2)),
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x2A, 0x58, 0x47)));

        _infoPalette = new(
            "\uE946",
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x38, 0xBD, 0xF8)),
            new SolidColorBrush(ColorHelper.FromArgb(0x1F, 0x38, 0xBD, 0xF8)),
            new SolidColorBrush(ColorHelper.FromArgb(0x4D, 0x38, 0xBD, 0xF8)),
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0x4D, 0x63)));

        _warningPalette = new(
            "\uE7BA",
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0xFA, 0x00)),
            new SolidColorBrush(ColorHelper.FromArgb(0x1F, 0xFF, 0xFA, 0x00)),
            new SolidColorBrush(ColorHelper.FromArgb(0x4D, 0xFF, 0xFA, 0x00)),
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x5E, 0x5B, 0x24)));

        _errorPalette = new(
            "\uEA39",
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0x6B, 0x5B)),
            new SolidColorBrush(ColorHelper.FromArgb(0x24, 0xFF, 0x6B, 0x5B)),
            new SolidColorBrush(ColorHelper.FromArgb(0x59, 0xFF, 0x6B, 0x5B)),
            new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x6E, 0x35, 0x30)));

        Unloaded += (_, _) => Stop();
    }

    public event EventHandler<string>? ActionClicked;
    public event EventHandler? DismissRequested;

    public void Show(TransientNotice? notice)
    {
        if (_disposed)
            return;

        if (notice is null)
        {
            HideAnimated();
            return;
        }

        StopCountdown();
        StopActiveAnimation();

        var wasHidden = Visibility != Visibility.Visible || _isHiding;
        _isHiding = false;
        _currentNotice = notice;

        ApplySeverityVisuals(notice.Severity);

        TitleText.Text = notice.Title;
        var hasMessage = !string.IsNullOrWhiteSpace(notice.Message);
        MessageText.Text = notice.Message;
        MessageText.Visibility = hasMessage ? Visibility.Visible : Visibility.Collapsed;

        var tooltip = !string.IsNullOrWhiteSpace(notice.ToolTip)
            ? notice.ToolTip
            : hasMessage ? notice.Message : notice.Title;
        ToolTipService.SetToolTip(TextHost, tooltip);
        ToolTipService.SetToolTip(MessageText, tooltip);

        var hasAction = !string.IsNullOrWhiteSpace(notice.ActionLabel) && !string.IsNullOrWhiteSpace(notice.ActionTarget);
        ActionButton.Content = hasAction ? notice.ActionLabel : string.Empty;
        ActionButton.Tag = hasAction ? notice.ActionTarget : null;
        ActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;

        AutomationProperties.SetName(ToastCard, hasMessage ? $"{notice.Title}：{notice.Message}" : notice.Title);

        ConfigureCountdown(GetAutoDismissDuration(notice));

        Visibility = Visibility.Visible;
        IsHitTestVisible = true;
        PlayEnterAnimation(wasHidden);
    }

    public void Stop()
    {
        StopCountdown();
        StopActiveAnimation();
        _isPointerOver = false;
        _isHiding = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        if (_countdownTimer is not null)
        {
            _countdownTimer.Tick -= CountdownTimer_Tick;
            _countdownTimer = null;
        }
        _currentNotice = null;
    }

    private void ApplySeverityVisuals(NoticeSeverity severity)
    {
        var palette = severity switch
        {
            NoticeSeverity.Success => _successPalette,
            NoticeSeverity.Warning => _warningPalette,
            NoticeSeverity.Error => _errorPalette,
            _ => _infoPalette
        };

        AccentBar.Background = palette.Accent;
        IconBadge.Background = palette.IconBg;
        IconBadge.BorderBrush = palette.IconBorder;
        SeverityIcon.Glyph = palette.Glyph;
        SeverityIcon.Foreground = palette.Accent;
        ToastCard.Stroke = palette.CardStroke;
        CountdownBar.Fill = palette.Accent;
    }

    private static TimeSpan GetAutoDismissDuration(TransientNotice notice)
    {
        if (notice.Severity == NoticeSeverity.Error)
            return TimeSpan.Zero;
        if (notice.Severity == NoticeSeverity.Warning)
            return LongAutoDismiss;

        var hasAction = !string.IsNullOrWhiteSpace(notice.ActionLabel) && !string.IsNullOrWhiteSpace(notice.ActionTarget);
        return hasAction ? LongAutoDismiss : ShortAutoDismiss;
    }

    private void ConfigureCountdown(TimeSpan duration)
    {
        _totalDuration = duration;
        _remainingDuration = duration;

        if (duration <= TimeSpan.Zero)
        {
            CountdownHost.Visibility = Visibility.Collapsed;
            CountdownScale.ScaleX = 0;
            return;
        }

        CountdownHost.Visibility = Visibility.Visible;
        CountdownScale.ScaleX = 1;

        if (_isPointerOver)
            return;

        EnsureCountdownTimer();
        if (_countdownTimer is not null)
        {
            _tickStopwatch.Restart();
            _countdownTimer.Start();
        }
    }

    private void EnsureCountdownTimer()
    {
        if (_countdownTimer is not null || DispatcherQueue is null)
            return;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = CountdownTickInterval;
        timer.Tick += CountdownTimer_Tick;
        _countdownTimer = timer;
    }

    private void CountdownTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _currentNotice is null || _isPointerOver || _totalDuration <= TimeSpan.Zero)
        {
            StopCountdown();
            return;
        }

        var elapsed = _tickStopwatch.Elapsed;
        _tickStopwatch.Restart();
        _remainingDuration -= elapsed;

        if (_remainingDuration <= TimeSpan.Zero)
        {
            _remainingDuration = TimeSpan.Zero;
            CountdownScale.ScaleX = 0;
            StopCountdown();
            DismissRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        CountdownScale.ScaleX = Math.Clamp(_remainingDuration.TotalMilliseconds / _totalDuration.TotalMilliseconds, 0d, 1d);
    }

    private void StopCountdown()
    {
        _countdownTimer?.Stop();
        _tickStopwatch.Stop();
    }

    private void HideAnimated()
    {
        StopCountdown();
        _currentNotice = null;
        _isPointerOver = false;

        if (Visibility != Visibility.Visible || _isHiding)
        {
            StopActiveAnimation();
            Visibility = Visibility.Collapsed;
            IsHitTestVisible = false;
            ToastRoot.Opacity = 0;
            CardTranslate.Y = -12;
            return;
        }

        StopActiveAnimation();
        _isHiding = true;
        IsHitTestVisible = false;

        var version = ++_animationVersion;
        var storyboard = CreateSlideFadeStoryboard(
            fromOpacity: ToastRoot.Opacity,
            toOpacity: 0,
            fromY: CardTranslate.Y,
            toY: -10,
            duration: ExitDuration,
            easingMode: EasingMode.EaseIn);

        storyboard.Completed += (_, _) =>
        {
            if (_disposed || version != _animationVersion)
                return;

            _activeStoryboard = null;
            _isHiding = false;
            Visibility = Visibility.Collapsed;
            IsHitTestVisible = false;
            ToastRoot.Opacity = 0;
            CardTranslate.Y = -12;
        };

        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void PlayEnterAnimation(bool fromHidden)
    {
        var version = ++_animationVersion;
        var startOpacity = fromHidden ? 0d : 0.72d;
        var startY = fromHidden ? -12d : -6d;

        ToastRoot.Opacity = startOpacity;
        CardTranslate.Y = startY;

        var storyboard = CreateSlideFadeStoryboard(
            fromOpacity: startOpacity,
            toOpacity: 1d,
            fromY: startY,
            toY: 0d,
            duration: EnterDuration,
            easingMode: EasingMode.EaseOut);

        storyboard.Completed += (_, _) =>
        {
            if (_disposed || version != _animationVersion)
                return;

            _activeStoryboard = null;
            ToastRoot.Opacity = 1d;
            CardTranslate.Y = 0d;
        };

        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private Storyboard CreateSlideFadeStoryboard(
        double fromOpacity,
        double toOpacity,
        double fromY,
        double toY,
        TimeSpan duration,
        EasingMode easingMode)
    {
        var opacityAnimation = new DoubleAnimation
        {
            From = fromOpacity,
            To = toOpacity,
            Duration = new Duration(duration),
            EasingFunction = new CubicEase { EasingMode = easingMode }
        };
        Storyboard.SetTarget(opacityAnimation, ToastRoot);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");

        var slideAnimation = new DoubleAnimation
        {
            From = fromY,
            To = toY,
            Duration = new Duration(duration),
            EasingFunction = new CubicEase { EasingMode = easingMode }
        };
        Storyboard.SetTarget(slideAnimation, CardTranslate);
        Storyboard.SetTargetProperty(slideAnimation, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(opacityAnimation);
        storyboard.Children.Add(slideAnimation);
        return storyboard;
    }

    private void StopActiveAnimation()
    {
        _animationVersion++;
        if (_activeStoryboard is not null)
        {
            _activeStoryboard.Stop();
            _activeStoryboard = null;
        }
    }

    private void ToastRoot_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed)
            return;

        _isPointerOver = true;
        if (_countdownTimer is { IsRunning: true })
        {
            _remainingDuration = TimeSpan.FromMilliseconds(
                Math.Max(0d, _remainingDuration.TotalMilliseconds - _tickStopwatch.Elapsed.TotalMilliseconds));
            StopCountdown();
            if (_totalDuration > TimeSpan.Zero)
                CountdownScale.ScaleX = Math.Clamp(_remainingDuration.TotalMilliseconds / _totalDuration.TotalMilliseconds, 0d, 1d);
        }
    }

    private void ToastRoot_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed)
            return;

        _isPointerOver = false;
        if (_currentNotice is not null && _totalDuration > TimeSpan.Zero && _remainingDuration > TimeSpan.Zero)
        {
            EnsureCountdownTimer();
            if (_countdownTimer is not null)
            {
                _tickStopwatch.Restart();
                _countdownTimer.Start();
            }
        }
    }

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;

        var target = _currentNotice?.ActionTarget ?? ActionButton.Tag as string;
        DismissRequested?.Invoke(this, EventArgs.Empty);
        if (!string.IsNullOrWhiteSpace(target))
            ActionClicked?.Invoke(this, target);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;

        DismissRequested?.Invoke(this, EventArgs.Empty);
    }

    private readonly record struct SeverityPalette(
        string Glyph,
        SolidColorBrush Accent,
        SolidColorBrush IconBg,
        SolidColorBrush IconBorder,
        SolidColorBrush CardStroke);
}
