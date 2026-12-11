using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Controls;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;

namespace KinectController.Views;

/// <summary>
/// A small level display at the bottom of the main screen while the hand slider is held, like the one Windows
/// shows for the volume keys, so the slider can be used from across the room. Never takes the focus or a click,
/// and shows even when the main window is hidden.
/// </summary>
public sealed class SliderOverlay : Window
{
    private const double Linger = 1.4;
    private readonly TextBlock _caption = new() { FontSize = 12.5, Foreground = Paint.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _moved = new() { FontSize = 13, Foreground = Paint.Muted, Margin = new Thickness(10, 0, 0, 0) };
    private readonly TextBlock _value = new() { FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = Paint.Text, Margin = new Thickness(0, 1, 0, 4) };
    private readonly MeterBar _bar = new() { Height = 10 };
    private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Paint.Muted, Margin = new Thickness(0, 7, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };

    public SliderOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 380;
        Height = 124;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var top = new DockPanel();
        DockPanel.SetDock(_moved, Dock.Right);
        top.Children.Add(_moved);
        top.Children.Add(_caption);
        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(_value);
        stack.Children.Add(_bar);
        stack.Children.Add(_hint);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x16, 0x1A, 0x21)),
            BorderBrush = Paint.Solid(0x2B, 0x33, 0x44),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 13, 20, 12),
            Child = stack,
        };
        _timer.Tick += (_, _) => Refresh();
    }

    /// <summary>A hand just took hold of the slider.</summary>
    public void Wake()
    {
        if (!Hub.Config.Settings.Slider.ShowOverlay) return;
        if (!IsVisible)
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Bottom - Height - 72;
            Show();
        }
        Refresh();
        _timer.Start();
    }

    /// <summary>Shows a made-up reading without waiting for a hand (for the screenshot check).</summary>
    public void Preview(SliderFeedback fb)
    {
        Left = SystemParameters.WorkArea.Left + 40;
        Top = SystemParameters.WorkArea.Top + 40;
        Show();
        Render(fb, Clock.Now);
    }

    private void Refresh()
    {
        var fb = Hub.Media.Feedback;
        double now = Clock.Now;
        if (!fb.Holding && now - fb.EndedAt > Linger)
        {
            _timer.Stop();
            Hide();
            return;
        }
        Render(fb, now);
    }

    private void Render(SliderFeedback fb, double now)
    {
        var s = Hub.Config.Settings.Slider;
        _moved.Text = "";
        switch (fb.Axis)
        {
            case SliderAxis.Scrub when fb.Media is { } media:
                var position = fb.Position;
                if (media.Playing && fb.Holding) position += TimeSpan.FromSeconds(Math.Max(0, now - fb.PublishedAt));
                if (position > media.Duration) position = media.Duration;
                _caption.Text = string.IsNullOrEmpty(media.Title) ? media.App : $"{media.App} · {media.Title}";
                _value.Text = $"{MediaControl.Time(position)} / {MediaControl.Time(media.Duration)}";
                _bar.Value = media.Duration > TimeSpan.Zero ? position / media.Duration : 0;
                if (Math.Abs(fb.Moved.TotalSeconds) >= 1)
                    _moved.Text = (fb.Moved < TimeSpan.Zero ? "−" : "+") + MediaControl.Time(fb.Moved.Duration());
                break;
            case SliderAxis.Scrub:
                _caption.Text = "Moving through the song";
                _value.Text = "—";
                _bar.Value = 0;
                break;
            default:
                _caption.Text = fb.Axis == SliderAxis.Volume ? "Volume · " + fb.VolumeName : "Hand slider";
                _value.Text = fb.VolumeText ?? (s.Volume ? "—" : "");
                _bar.Value = fb.Volume ?? 0;
                break;
        }

        if (fb.Problem != null)
        {
            _hint.Text = fb.Problem;
            _hint.Foreground = Paint.Warn;
        }
        else
        {
            _hint.Foreground = Paint.Muted;
            _hint.Text = !fb.Holding ? "Done"
                : fb.Axis != SliderAxis.None ? "Close your hand or drop it to let go"
                : s.Volume && s.Scrub ? "Up or down for volume, sideways to move through the song"
                : s.Volume ? "Up or down for volume" : "Sideways to move through the song";
        }
        _bar.Hot = fb.Holding;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Never activated, never in Alt+Tab, and clicks go straight through to whatever is underneath.
        var hwnd = new WindowInteropHelper(this).Handle;
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style | WsExNoActivate | WsExTransparent | WsExToolWindow));
    }

    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000, WsExTransparent = 0x20, WsExToolWindow = 0x80;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
