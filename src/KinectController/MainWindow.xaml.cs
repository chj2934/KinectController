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

        _pages = new IPage[] { new LiveView(), new GesturesView(), new TargetsView(), new RulesView(), new SettingsView() };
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
        string[] names = { "live", "gestures", "targets", "rules", "settings" };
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
            var dialog = new ActionDialog(new ActionDef { Kind = kind }) { Owner = this };
            dialog.Show();
            await Task.Delay(700);
            Save((FrameworkElement)dialog.Content, Path.Combine(folder, $"dialog-{kind}.png"), dialog.Background);
            dialog.Close();
        }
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
