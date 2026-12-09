using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KinectController.Core;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace KinectController;

public partial class App : Application
{
    private Mutex? _single;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _pauseItem;
    private MainWindow? _window;
    private bool _hintShown;

    /// <summary>True once the user has chosen Exit, so closing the window really closes the app.</summary>
    public static bool Quitting { get; private set; }

    public static ImageSource? WindowIcon { get; private set; }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(e.Args, name);
            return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null;
        }

        bool demo = e.Args.Contains("--demo");
        string? shots = Arg("--screenshots");
        string folder = Arg("--data") ?? (demo ? Path.Combine(ConfigStore.DefaultFolder, "demo") : ConfigStore.DefaultFolder);

        if (!demo)
        {
            _single = new Mutex(true, "KinectController.SingleInstance", out bool first);
            if (!first)
            {
                MessageBox.Show("Kinect Controller is already running. Look for its icon near the clock.", "Kinect Controller");
                Shutdown();
                return;
            }
        }

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            try { File.AppendAllText(Path.Combine(folder, "errors.log"), $"{DateTime.Now:s} {args.Exception}\n\n"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (shots != null) Environment.Exit(1); // unattended layout check: fail fast instead of waiting on a dialog
            MessageBox.Show("Something went wrong:\n\n" + args.Exception.Message + "\n\nDetails were saved to errors.log in the data folder.",
                "Kinect Controller", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        Hub.Init(folder, demo);

        using var icon = MakeIcon();
        WindowIcon = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        WindowIcon.Freeze();

        _window = new MainWindow();
        CreateTray((Drawing.Icon)icon.Clone());

        if (shots != null || !Hub.Config.Settings.StartMinimized || demo) _window.Show();
        Hub.Sensor.Start();

        if (shots != null) _ = _window.CaptureScreensAsync(shots).ContinueWith(_ => Dispatcher.Invoke(Quit));
    }

    private void CreateTray(Drawing.Icon icon)
    {
        _pauseItem = new Forms.ToolStripMenuItem("Pause gestures", null, (_, _) => { Hub.Engine.Armed = !Hub.Engine.Armed; _window?.RefreshArmed(); });
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Kinect Controller", null, (_, _) => ShowWindow());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        menu.Opening += (_, _) => _pauseItem.Text = Hub.Engine.Armed ? "Pause gestures" : "Resume gestures";

        _tray = new Forms.NotifyIcon { Icon = icon, Text = "Kinect Controller", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    public void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Called when the window is closed to the tray, so the user knows the app is still listening.</summary>
    public void HintStillRunning()
    {
        if (_hintShown || _tray == null) return;
        _hintShown = true;
        _tray.ShowBalloonTip(4000, "Still watching for gestures",
            "Kinect Controller keeps running here. Right-click this icon to pause or exit.", Forms.ToolTipIcon.Info);
    }

    public void Quit()
    {
        Quitting = true;
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        Shutdown();
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        Hub.Shutdown();
        _single?.Dispose();
    }

    private static Drawing.Icon MakeIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var back = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x4C, 0x8D, 0xFF));
            g.FillEllipse(back, 1, 1, 30, 30);
            using var pen = new Drawing.Pen(Drawing.Color.White, 2.6f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round,
            };
            g.FillEllipse(Drawing.Brushes.White, 13, 5, 6, 6);  // head
            g.DrawLine(pen, 16, 12, 16, 20);                    // spine
            g.DrawLine(pen, 16, 14, 9, 9);                      // raised arm
            g.DrawLine(pen, 16, 14, 23, 17);                    // other arm
            g.DrawLine(pen, 16, 20, 12, 26);
            g.DrawLine(pen, 16, 20, 20, 26);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
