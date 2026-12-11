using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;
using KinectController.Services;
using Microsoft.Win32;

namespace KinectController.Views;

public partial class SettingsView : UserControl, IPage
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "KinectController";

    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(400) };
    // True until the first Shown(): sliders raise ValueChanged while the XAML is still being loaded.
    private bool _loading = true;
    private bool _calibrating, _rebuildOnSave;
    private double _calibrateUntil;
    private int _ticks;

    private static Settings S => Hub.Config.Settings;

    public SettingsView()
    {
        InitializeComponent();
        _saveSoon.Tick += (_, _) => Flush();
    }

    public void Shown()
    {
        _loading = true;
        SoundsBox.IsChecked = S.FeedbackSounds;
        StartArmedBox.IsChecked = S.StartArmed;
        TrayBox.IsChecked = S.MinimizeToTray;
        StartHiddenBox.IsChecked = S.StartMinimized;
        AutostartBox.IsChecked = IsAutostart();
        LockSoundBox.IsChecked = S.LockSound;
        SeatedBox.IsChecked = S.Kinect1Seated;
        SeatedBox.Visibility = Hub.Kinect1Installed ? Visibility.Visible : Visibility.Collapsed;
        SnapLevel.Value = S.Snap.MinLevelDb;
        RayBox.SelectedIndex = (int)S.PointingModel;
        DwellSlider.Value = S.DwellSeconds;
        AimSlider.Value = S.AimToleranceDeg;
        CountdownSlider.Value = S.CountdownSeconds;
        ExamplesSlider.Value = S.ExamplesPerSession;
        _loading = false;
        RefreshLabels();
        _ = RefreshHueAsync();
        _ = RefreshVoicemeeterAsync();
    }

    public void Hidden()
    {
        if (_calibrating) FinishCalibration();
        if (_saveSoon.IsEnabled) Flush();
    }

    private void Flush()
    {
        _saveSoon.Stop();
        Hub.Apply(_rebuildOnSave);
        _rebuildOnSave = false;
    }

    private void SaveSoon(bool rebuild = false)
    {
        _rebuildOnSave |= rebuild;
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void RefreshLabels()
    {
        SnapLevelText.Text = S.Snap.MinLevelDb <= -60 ? "very sensitive" : S.Snap.MinLevelDb <= -45 ? "sensitive" : S.Snap.MinLevelDb <= -32 ? "normal" : "loud snaps only";
        DwellText.Text = $"{S.DwellSeconds:F1} s";
        AimText.Text = $"{S.AimToleranceDeg:F0}°";
        CountdownText.Text = $"{S.CountdownSeconds} s";
        ExamplesText.Text = S.ExamplesPerSession.ToString();
    }

    public void Tick(LiveState state)
    {
        double span = Math.Max(20, S.Snap.MinLevelDb + 14 - state.SnapFloorDb);
        SnapMeter.Value = (state.SnapLevelDb - state.SnapFloorDb) / span;
        SnapMeter.Mark = Math.Clamp((S.Snap.MinLevelDb - state.SnapFloorDb) / span, 0, 1);
        bool heard = state.Time - state.LastSnapTime < 0.5;
        SnapMeter.Hot = heard;
        SnapHeard.Visibility = heard ? Visibility.Visible : Visibility.Hidden;

        if (_calibrating)
        {
            int n = Hub.Engine.SnapCalibration?.Count ?? 0;
            CalibrateText.Text = $"Snap your fingers 5 times, about a second apart…  {n} heard";
            if (n >= 5 || Clock.Now > _calibrateUntil) FinishCalibration();
        }

        if (++_ticks % 30 != 1) return;
        float h = Hub.Sensor.SensorHeight;
        SensorInfo.Text = (h > 0.2f
            ? $"The Kinect sits about {h:F2} m above the floor."
            : "The Kinect cannot see the floor from where it sits, which is fine.")
            + " Its lights stay on while this app is running. If you move the Kinect, redo your targets' pointing samples.";
    }

    // ---- General ----

    private void OnGeneralChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.FeedbackSounds = SoundsBox.IsChecked == true;
        S.StartArmed = StartArmedBox.IsChecked == true;
        S.MinimizeToTray = TrayBox.IsChecked == true;
        S.StartMinimized = StartHiddenBox.IsChecked == true;
        S.LockSound = LockSoundBox.IsChecked == true;
        S.Kinect1Seated = SeatedBox.IsChecked == true;
        Hub.Apply(rebuild: false);
    }

    private static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private void OnAutostartChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (AutostartBox.IsChecked == true) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(RunValue, false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            AutostartBox.IsChecked = IsAutostart();
            Hub.Engine.Log(LogKind.Error, "Windows did not allow changing the start-up setting: " + ex.Message);
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        using (Process.Start(new ProcessStartInfo { FileName = Hub.Store.Folder, UseShellExecute = true })) { }
    }

    // ---- Snaps ----

    private void OnSnapLevelChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        S.Snap.MinLevelDb = Math.Round(e.NewValue); // read live by the detector
        RefreshLabels();
        SaveSoon();
    }

    private void OnCalibrate(object sender, RoutedEventArgs e)
    {
        if (_calibrating)
        {
            FinishCalibration();
            return;
        }
        Hub.Engine.StartSnapCalibration();
        _calibrating = true;
        _calibrateUntil = Clock.Now + 14;
        CalibrateButton.Content = "Stop";
        CalibrateText.Foreground = (Brush)FindResource("Text");
    }

    private void FinishCalibration()
    {
        _calibrating = false;
        CalibrateButton.Content = "Set it from my snaps";
        var snaps = Hub.Engine.StopSnapCalibration();
        if (snaps.Count >= 3)
        {
            S.Snap.MinLevelDb = Math.Clamp(SnapDetector.CalibratedMinLevel(snaps), SnapLevel.Minimum, SnapLevel.Maximum);
            _loading = true;
            SnapLevel.Value = S.Snap.MinLevelDb;
            _loading = false;
            RefreshLabels();
            Hub.Apply(rebuild: false);
            CalibrateText.Text = $"Set from {snaps.Count} snaps. Quieter clicks than yours will now be ignored.";
            CalibrateText.Foreground = (Brush)FindResource("Good");
        }
        else
        {
            CalibrateText.Text = snaps.Count == 0
                ? "No snaps heard. Try again closer to the Kinect, and check its microphone is not muted in Windows sound settings."
                : $"Only {snaps.Count} heard, which is too few to go on. Try again a little louder or closer.";
            CalibrateText.Foreground = (Brush)FindResource("Warn");
        }
    }

    // ---- Pointing / recording ----

    private void OnRayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RayBox.SelectedIndex < 0) return;
        S.PointingModel = (RayModel)RayBox.SelectedIndex;
        Hub.Apply(); // targets are re-placed using the new way of reading a pointing arm
    }

    private void OnPointingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        S.DwellSeconds = Math.Round(DwellSlider.Value, 1);
        S.AimToleranceDeg = Math.Round(AimSlider.Value);
        RefreshLabels();
        SaveSoon();
    }

    private void OnRecordingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        S.CountdownSeconds = (int)CountdownSlider.Value;
        S.ExamplesPerSession = (int)ExamplesSlider.Value;
        RefreshLabels();
        SaveSoon();
    }

    // ---- Voicemeeter ----

    private async Task RefreshVoicemeeterAsync()
    {
        try
        {
            var info = await Task.Run(() => Hub.Runner.Voicemeeter.GetInfo());
            VmStatus.Text = $"{info.Edition} is running. Its hardware outputs:";
            VmBuses.ItemsSource = info.Buses.Where(b => b.Physical)
                .Select(b => new { b.Name, Device = string.IsNullOrEmpty(b.Device) ? "nothing connected" : b.Device }).ToList();
            VmDot.Fill = (Brush)FindResource("Good");
        }
        catch (VoicemeeterException ex)
        {
            VmStatus.Text = ex.Message + " Start Voicemeeter and press Refresh.";
            VmBuses.ItemsSource = null;
            VmDot.Fill = (Brush)FindResource("Warn");
        }
    }

    private async void OnVmRefresh(object sender, RoutedEventArgs e) => await RefreshVoicemeeterAsync();

    private async void OnVmRestart(object sender, RoutedEventArgs e)
    {
        if (Hub.Demo)
        {
            VmStatus.Text = "Demo mode never controls real devices.";
            return;
        }
        VmRestartButton.IsEnabled = false;
        try
        {
            await Task.Run(() => Hub.Runner.Voicemeeter.RunScript(VoicemeeterRouting.RestartCommand + "=1"));
            VmStatus.Text = "Voicemeeter is restarting its audio engine; sound comes back in a moment.";
            VmDot.Fill = (Brush)FindResource("Good");
        }
        catch (VoicemeeterException ex)
        {
            VmStatus.Text = ex.Message;
            VmDot.Fill = (Brush)FindResource("Warn");
        }
        finally
        {
            VmRestartButton.IsEnabled = true;
        }
    }

    // ---- Hue ----

    private async Task RefreshHueAsync()
    {
        var hue = Hub.Runner.Hue;
        if (!hue.Configured)
        {
            HueSetup.Visibility = Visibility.Visible;
            HueConnected.Visibility = Visibility.Collapsed;
            HueDot.Fill = (Brush)FindResource("Line");
            HueStatus.Text = "Not connected. This works with lights on a Hue Bridge that is on the same network as this PC.";
            if (string.IsNullOrEmpty(HueIp.Text)) HueIp.Text = S.Hue.BridgeIp ?? "";
            return;
        }

        HueSetup.Visibility = Visibility.Collapsed;
        HueConnected.Visibility = Visibility.Visible;
        HueStatus.Text = "Connecting to the bridge…";
        try
        {
            var things = (await hue.ListAsync()).Where(r => r.Type != "scene").ToList();
            HueLights.ItemsSource = things;
            int lights = things.Count(t => t.Type == "light");
            HueStatus.Text = $"Connected to the bridge at {hue.BridgeIp}. It has {lights} light{(lights == 1 ? "" : "s")}.";
            HueDot.Fill = (Brush)FindResource("Good");
        }
        catch (HueException ex)
        {
            HueLights.ItemsSource = null;
            HueStatus.Text = ex.Message;
            HueDot.Fill = (Brush)FindResource("Bad");
        }
    }

    private async void OnHueFind(object sender, RoutedEventArgs e)
    {
        HueFind.IsEnabled = false;
        HueStatus.Text = "Looking for a Hue Bridge on your network…";
        try
        {
            var found = await Hub.Runner.Hue.DiscoverAsync();
            if (found.Count > 0)
            {
                HueIp.Text = found[0].Ip;
                HueStatus.Text = $"Found “{found[0].Name}” at {found[0].Ip}. Press the round button on it, then click Pair.";
            }
            else
            {
                HueStatus.Text = "No Hue Bridge answered on this network. If you know its address (the Hue app shows it under Settings › My Hue system), type it in. "
                                 + "Hue bulbs used over Bluetooth only, without a bridge, cannot be reached this way.";
            }
        }
        finally
        {
            HueFind.IsEnabled = true;
        }
    }

    private async void OnHuePair(object sender, RoutedEventArgs e)
    {
        string ip = HueIp.Text.Trim();
        if (!IPAddress.TryParse(ip, out _))
        {
            HueStatus.Text = "Enter the bridge's address first (for example 192.168.1.20), or click “Find it for me”.";
            return;
        }
        HuePair.IsEnabled = false;
        try
        {
            string key = await Hub.Runner.Hue.PairAsync(ip);
            S.Hue.BridgeIp = ip;
            S.Hue.AppKey = Secret.Protect(key);
            Hub.ApplyHue();
            Hub.Apply(rebuild: false);
            await RefreshHueAsync();
        }
        catch (HueException ex)
        {
            HueStatus.Text = ex.Message;
        }
        finally
        {
            HuePair.IsEnabled = true;
        }
    }

    private async void OnHueTest(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not HueResource r) return;
        try
        {
            HueStatus.Text = await Hub.Runner.Hue.ExecuteAsync(new ActionDef
            {
                Kind = ActionKind.Hue, HueCommand = HueCommand.Toggle, HueType = r.Type, HueId = r.Id, HueName = r.Name,
            });
        }
        catch (HueException ex)
        {
            HueStatus.Text = ex.Message;
        }
    }

    private async void OnHueRefresh(object sender, RoutedEventArgs e) => await RefreshHueAsync();

    private async void OnHueForget(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this)!, "Disconnect from the Hue Bridge? Rules that control Hue lights will stop working until you pair again.",
                "Disconnect Hue", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        S.Hue.AppKey = null;
        Hub.ApplyHue();
        Hub.Apply(rebuild: false);
        await RefreshHueAsync();
    }
}
