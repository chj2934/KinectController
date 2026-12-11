using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Views;

namespace KinectController;

/// <summary>A screen in the main window. Tick is called about 30 times a second while the screen is showing.</summary>
public interface IPage
{
    void Shown();
    void Hidden();
    void Tick(LiveState state);
}

public partial class MainWindow : Window
{
    private readonly IPage[] _pages;
    private readonly DispatcherTimer _timer;
    private IPage? _current;
    private int _ticks;

    public MainWindow()
    {
        InitializeComponent();
        Icon = App.WindowIcon;
        if (Hub.Demo) Tagline.Text = "Demo mode: a simulated person, and nothing real is controlled";

        _pages = new IPage[] { new LiveView(), new GesturesView(), new TargetsView(), new RulesView(), new AudioView(), new SettingsView() };
        Nav.SelectedIndex = 0;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => OnTick();
        IsVisibleChanged += (_, _) =>
        {
            // Nothing is drawn while the window is hidden in the tray; recognition carries on regardless.
            if (IsVisible) { _timer.Start(); _current?.Shown(); }
            else { _timer.Stop(); _current?.Hidden(); }
        };

        Hub.Sensor.StatusChanged += () => Dispatcher.BeginInvoke(RefreshSensor);
        RefreshSensor();
        RefreshArmed();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int dark = 1; // dark title bar to match the rest of the window
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (App.Quitting) return;
        var app = (App)Application.Current;
        if (Hub.Config.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            app.HintStillRunning();
        }
        else
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(app.Quit);
        }
    }

    private void OnNav(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedIndex < 0) return;
        _current?.Hidden();
        _current = _pages[Nav.SelectedIndex];
        Page.Content = _current;
        if (IsVisible) _current.Shown();
    }

    private void OnTick()
    {
        var state = Hub.Engine.Live;
        _current?.Tick(state);
        if (++_ticks % 15 != 0) return;
        PerfText.Text = state.FramesPerSecond > 1
            ? $"{state.FramesPerSecond:F0} frames/s · {state.ProcessMicros / 1000:F2} ms each"
            : "Waiting for frames…";
    }

    private void RefreshSensor()
    {
        SensorDot.Fill = (Brush)FindResource(Hub.Sensor.Available ? "Good" : "Warn");
        SensorText.Text = Hub.Sensor.Status;
    }

    public void RefreshArmed()
    {
        bool on = Hub.Engine.Armed;
        ArmedSwitch.IsChecked = on;
        ArmedText.Text = on ? "Gestures on" : "Gestures paused";
        ArmedHint.Text = on ? "Rules run when a gesture is recognised." : "Gestures are shown here but nothing is switched.";
    }

    private void OnArmedClick(object sender, RoutedEventArgs e)
    {
        Hub.Engine.Armed = ArmedSwitch.IsChecked == true;
        RefreshArmed();
    }

    /// <summary>
    /// Renders each screen, the recording overlays and every action dialog to PNG files (the app's own pixels
    /// only, never the desktop). A layout check for development: run with --demo --screenshots &lt;folder&gt;.
    /// </summary>
    public async Task CaptureScreensAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        await Task.Delay(6500); // long enough for the demo figure to act something out
        string[] names = { "live", "gestures", "targets", "rules", "audio", "settings" };
        for (int i = 0; i < _pages.Length; i++)
        {
            Nav.SelectedIndex = i;
            await Task.Delay(900);
            Save((FrameworkElement)Content, Path.Combine(folder, $"{i + 1}-{names[i]}.png"));
        }
        if (!Hub.Demo) return;

        void Click(int page, string button) =>
            ((Button)((FrameworkElement)_pages[page]).FindName(button)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Nav.SelectedIndex = 1;
        await Task.Delay(300);
        Click(1, "RecordButton");
        await Task.Delay(2500);
        Save((FrameworkElement)Content, Path.Combine(folder, "6-recording-countdown.png"));
        await Task.Delay(9000);
        Save((FrameworkElement)Content, Path.Combine(folder, "7-recording-progress.png"));
        Click(1, "RecordButton"); // stop
        await Task.Delay(500);
        Save((FrameworkElement)Content, Path.Combine(folder, "8-recording-done.png"));

        Nav.SelectedIndex = 2;
        await Task.Delay(300);
        Click(2, "CaptureButton");
        await Task.Delay(6500);
        Save((FrameworkElement)Content, Path.Combine(folder, "9-target-capture.png"));
        Click(2, "CaptureButton"); // cancel

        foreach (var kind in Enum.GetValues<ActionKind>())
        {
            // An action from the demo's rules when there is one, so the dialog shows something filled in.
            var sample = Hub.Config.Rules.SelectMany(r => r.Actions).FirstOrDefault(a => a.Kind == kind) ?? new ActionDef { Kind = kind };
            var dialog = new ActionDialog(sample) { Owner = this };
            dialog.Show();
            await Task.Delay(700);
            Save((FrameworkElement)dialog.Content, Path.Combine(folder, $"dialog-{kind}.png"), dialog.Background);
            dialog.Close();
        }

        // The on-screen level, for the volume and for moving through a song.
        var overlay = new SliderOverlay();
        var song = new Core.Actions.MediaNow("Spotify", "My Old Ways", true, true, TimeSpan.FromSeconds(84), TimeSpan.FromSeconds(298));
        var samples = new (string Name, Core.Actions.SliderFeedback Feedback)[]
        {
            ("volume", new() { Holding = true, Axis = Core.Recognition.SliderAxis.Volume, VolumeName = "Voicemeeter Virtual input 1 (Voicemeeter Input)", Volume = 0.45f, VolumeText = "45%", PublishedAt = Clock.Now }),
            ("scrub", new() { Holding = true, Axis = Core.Recognition.SliderAxis.Scrub, Media = song, Position = TimeSpan.FromSeconds(126), Moved = TimeSpan.FromSeconds(42), PublishedAt = Clock.Now }),
            ("problem", new() { Holding = true, Axis = Core.Recognition.SliderAxis.Scrub, Media = song with { CanSeek = false }, Problem = "Spotify does not let other apps move through what it is playing.", PublishedAt = Clock.Now }),
        };
        foreach (var (name, feedback) in samples)
        {
            overlay.Preview(feedback with { Media = feedback.Media is { } m ? m with { Playing = false } : null });
            await Task.Delay(300);
            Save((FrameworkElement)overlay.Content, Path.Combine(folder, $"overlay-{name}.png"));
        }
        overlay.Close();

        // The demo figure working the hand slider on the Live screen.
        Nav.SelectedIndex = 0;
        for (int i = 0; i < 800 && Hub.Engine.Live.Slider is not { Axis: Core.Recognition.SliderAxis.Volume, Offset: > 0.05 }; i++) await Task.Delay(50);
        await Task.Delay(120);
        Save((FrameworkElement)Content, Path.Combine(folder, "10-live-slider.png"));
    }

    private void Save(FrameworkElement root, string path, Brush? background = null)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            if (background != null) dc.DrawRectangle(background, null, rect);
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, rect);
        }
        var bitmap = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
