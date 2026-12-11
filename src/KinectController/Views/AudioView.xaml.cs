using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;

namespace KinectController.Views;

/// <summary>One tick box in the "what it turns up and down" list.</summary>
public sealed class VolumeChoice : Observable
{
    private bool _on;
    /// <summary>"Windows", "Strip[5]", "Bus[0]"...</summary>
    public required string Id { get; init; }
    /// <summary>What is saved and shown on the on-screen level.</summary>
    public required string Name { get; init; }
    /// <summary>What the tick box says.</summary>
    public required string Label { get; init; }
    public bool On { get => _on; set => Set(ref _on, value); }
}

public sealed class VolumeChoiceGroup
{
    public required string Header { get; init; }
    public int Columns { get; init; } = 1;
    public List<VolumeChoice> Items { get; } = new();
}

/// <summary>The hand slider: switch it on, choose what it changes, and see what it is doing.</summary>
public partial class AudioView : UserControl, IPage
{
    // The names Windows gives Voicemeeter's virtual inputs, in order.
    private static readonly string[] VirtualInputs = { "Voicemeeter Input", "Voicemeeter AUX Input", "Voicemeeter VAIO3 Input" };

    private readonly ObservableCollection<VolumeChoiceGroup> _groups = new();
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(400) };
    // True until the first Shown(): sliders raise ValueChanged while the XAML is still being loaded.
    private bool _loading = true, _peeking;
    private string? _windowsDevice;
    private VoicemeeterInfo? _voicemeeter;
    private int _ticks;

    private static SliderSettings S => Hub.Config.Settings.Slider;

    public AudioView()
    {
        InitializeComponent();
        TargetGroups.ItemsSource = _groups;
        _saveSoon.Tick += (_, _) => Flush();
    }

    public void Shown()
    {
        _loading = true;
        EnabledBox.IsChecked = S.Enabled;
        VolumeBox.IsChecked = S.Volume;
        ScrubBox.IsChecked = S.Scrub;
        OverlayBox.IsChecked = S.ShowOverlay;
        HandBox.SelectedIndex = (int)S.Hand;
        HoldSlider.Value = S.HoldSeconds;
        TravelSlider.Value = S.VolumeTravelCm;
        ScrubSlider.Value = S.ScrubSecondsPer10Cm;
        Kinect1Tip.Visibility = Hub.Kinect1Installed ? Visibility.Visible : Visibility.Collapsed;
        if (_groups.Count == 0) FillChoices();
        _loading = false;
        RefreshLabels();
        _ = PeekAsync(listChannels: true);
    }

    public void Hidden()
    {
        if (_saveSoon.IsEnabled) Flush();
    }

    public void Tick(LiveState state)
    {
        if (++_ticks % 3 == 0) ShowStatus(state);
        if (_ticks % 60 == 0) _ = PeekAsync(listChannels: false);
    }

    private void Flush()
    {
        _saveSoon.Stop();
        Hub.Apply(rebuild: false);
    }

    private void SaveSoon()
    {
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void RefreshLabels()
    {
        HoldText.Text = $"{S.HoldSeconds:F1} s";
        TravelText.Text = $"{S.VolumeTravelCm:F0} cm";
        ScrubText.Text = $"{S.ScrubSecondsPer10Cm:F0} s";
    }

    private void ShowStatus(LiveState state)
    {
        string text, brush = "Line";
        bool stale = Clock.Now - state.Time > 1.0 && !Hub.Demo;
        var slider = stale ? null : state.Slider;
        if (!S.Enabled) text = "Off. Use the switch above to turn it on.";
        else if (!S.Volume && !S.Scrub) text = "Tick up-and-down, left-and-right or both below.";
        else if (Hub.Engine.Recorder != null || Hub.Engine.Capture != null) text = "Waiting while a recording is in progress.";
        else if (slider == null)
        {
            bool someone = !stale && state.Body != null;
            text = !someone ? "Waiting for you to step in front of the Kinect."
                : Hub.Engine.Armed ? "Ready. Hold a hand out flat in front of your chest."
                : "Ready, but gestures are paused, so it will not change anything.";
            if (someone) brush = "Good";
        }
        else if (slider.Phase == SliderPhase.Arming)
        {
            text = slider.WaitingForOpen
                ? "Open your hand flat: the Kinect does not see it open yet."
                : $"Keep still… {slider.Progress * 100:F0}%";
            brush = slider.WaitingForOpen ? "Warn" : "Accent";
        }
        else
        {
            var fb = Hub.Media.Feedback;
            text = !Hub.Engine.Armed ? "Holding the slider, but gestures are paused, so nothing changes."
                : fb.Problem != null ? fb.Problem
                : slider.Axis == SliderAxis.Volume ? $"Volume {fb.VolumeText}"
                : slider.Axis == SliderAxis.Scrub ? fb.Media != null ? $"{fb.Media.App} at {MediaControl.Time(fb.Position)}" : "Moving through the song"
                : "Holding. Move up or down, or sideways.";
            brush = fb.Problem != null ? "Warn" : "Good";
        }
        StatusText.Text = text;
        StatusDot.Fill = (Brush)FindResource(brush);
    }

    // ---- What it turns up and down ----

    /// <summary>Builds the tick boxes: Windows, then Voicemeeter's faders when it is running.</summary>
    private void FillChoices()
    {
        var chosen = S.Volumes.Select(v => v.Id).ToHashSet();
        VolumeChoice Choice(string id, string name, string label) => new() { Id = id, Name = name, Label = label, On = chosen.Contains(id) };

        _groups.Clear();
        _groups.Add(new VolumeChoiceGroup
        {
            Header = "Windows",
            Items = { Choice(VolumeChannel.Windows, "Windows volume", _windowsDevice == null ? "Windows volume" : $"Windows volume: {_windowsDevice}") },
        });

        var vm = _voicemeeter;
        if (vm != null)
        {
            var virtualInputs = new VolumeChoiceGroup { Header = "Voicemeeter virtual inputs (where Windows and apps play into it)" };
            var outputs = new VolumeChoiceGroup { Header = "Voicemeeter outputs", Columns = 2 };
            var inputs = new VolumeChoiceGroup { Header = "Voicemeeter hardware inputs", Columns = 2 };
            int virtualIndex = 0;
            foreach (var strip in vm.Strips)
            {
                string what = !string.IsNullOrWhiteSpace(strip.Label) ? strip.Label
                    : strip.Physical ? strip.Device
                    : virtualIndex < VirtualInputs.Length ? VirtualInputs[virtualIndex] : "";
                if (!strip.Physical) virtualIndex++;
                bool known = !string.IsNullOrWhiteSpace(what);
                (strip.Physical ? inputs : virtualInputs).Items.Add(Choice($"Strip[{strip.Index}]",
                    strip.Name + (known ? $" ({what})" : ""), strip.Name + (known ? $": {what}" : "")));
            }
            foreach (var bus in vm.Buses)
            {
                string what = !string.IsNullOrWhiteSpace(bus.Label) ? bus.Label : bus.Device;
                bool known = !string.IsNullOrWhiteSpace(what);
                outputs.Items.Add(Choice($"Bus[{bus.Index}]", "output " + bus.Name + (known ? $" ({what})" : ""), bus.Name + (known ? $": {what}" : "")));
            }
            foreach (var g in new[] { virtualInputs, outputs, inputs }) if (g.Items.Count > 0) _groups.Add(g);
        }

        // Faders ticked earlier stay listed (and ticked) while Voicemeeter is not running, so they are not lost.
        var listed = _groups.SelectMany(g => g.Items).Select(c => c.Id).ToHashSet();
        var missing = S.Volumes.Where(v => !listed.Contains(v.Id)).ToList();
        if (missing.Count > 0)
        {
            var group = new VolumeChoiceGroup { Header = vm == null ? "Voicemeeter (not running right now)" : "Voicemeeter" };
            foreach (var v in missing) group.Items.Add(Choice(v.Id, v.Name ?? v.Id, v.Name ?? v.Id));
            _groups.Add(group);
        }
        RefreshHint();
    }

    private void RefreshHint()
    {
        var on = S.Volumes;
        TargetHint.Foreground = (Brush)FindResource(on.Count == 0 ? "Warn" : "Muted");
        TargetHint.Text = on.Count == 0
            ? "Nothing is ticked, so moving your hand up and down will not change anything."
            : on.Count > 1
                ? "The ticked ones move together, each from where it is, so the balance between them stays as it was."
            : on[0].Id != VolumeChannel.Windows
                ? "Moves that fader in Voicemeeter, from -60 dB (silent) up to 0 dB. A fader already above 0 dB is never raised further."
            : _windowsDevice?.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) == true
                ? "Windows plays into Voicemeeter. If the Windows volume does not change what you hear, tick Voicemeeter's virtual "
                  + "inputs instead: they change the volume whichever output the sound goes to."
                : "The same level as the volume icon by the clock.";
    }

    /// <summary>"now 45%", "all at 0.0 dB" or "now 0.0 / -6.0 dB": the current level of whatever is ticked.</summary>
    private static string Levels(SliderSettings s)
    {
        var levels = new List<string>();
        foreach (var v in VolumeGroup.Chosen(s, Hub.Runner.Voicemeeter))
        {
            try
            {
                levels.Add(v.Format(v.Read()));
            }
            catch (Exception e) when (e is VoicemeeterException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                return e.Message.TrimEnd('.');
            }
            finally
            {
                (v as IDisposable)?.Dispose();
            }
        }
        var distinct = levels.Distinct().ToList();
        return distinct.Count switch
        {
            0 => "",
            1 => (levels.Count > 1 ? "all at " : "now ") + distinct[0],
            _ => "now " + string.Join(" / ", levels),
        };
    }

    /// <summary>Reads (never changes) the current volume and what is playing, off the UI thread.</summary>
    private async Task PeekAsync(bool listChannels)
    {
        if (_peeking) return;
        _peeking = true;
        try
        {
            var settings = ConfigStore.Clone(S);
            var windows = await Task.Run(WindowsVolume.Peek);
            bool deviceChanged = windows?.Name != _windowsDevice;
            _windowsDevice = windows?.Name;
            if (listChannels)
            {
                _voicemeeter = await Task.Run(() =>
                {
                    try { return Hub.Runner.Voicemeeter.GetInfo(); }
                    catch (VoicemeeterException) { return null; }
                });
                FillChoices();
            }
            else if (deviceChanged)
            {
                FillChoices();
            }
            VolumeNow.Text = await Task.Run(() => Levels(settings));
            RefreshHint();

            MediaNow? media = null;
            string? failed = null;
            try
            {
                media = await Hub.Player.NowAsync();
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                failed = e.Message;
            }
            NowPlaying.Text = failed != null ? "Could not see what is playing: " + failed
                : media == null ? "Nothing is playing right now. Start something in Spotify, a browser or another player."
                : !media.CanSeek ? $"{media.App} is playing{Title(media)}, but it does not let other apps move through it."
                : $"{media.App} is {(media.Playing ? "playing" : "paused on")}{Title(media)}: {MediaControl.Time(media.Position)} of {MediaControl.Time(media.Duration)}.";
        }
        finally
        {
            _peeking = false;
        }

        static string Title(MediaNow m) => string.IsNullOrWhiteSpace(m.Title) ? "" : $" “{m.Title}”";
    }

    // ---- Changes ----

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Enabled = EnabledBox.IsChecked == true;
        S.Volume = VolumeBox.IsChecked == true;
        S.Scrub = ScrubBox.IsChecked == true;
        S.ShowOverlay = OverlayBox.IsChecked == true;
        Hub.Apply(rebuild: false);
    }

    private void OnHandChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HandBox.SelectedIndex < 0) return;
        S.Hand = (SliderHand)HandBox.SelectedIndex;
        Hub.Apply(rebuild: false);
    }

    private void OnTargetToggled(object sender, RoutedEventArgs e)
    {
        // A new list rather than changing the old one: the slider may be reading it on another thread.
        S.Volumes = _groups.SelectMany(g => g.Items).Where(c => c.On).Select(c => new VolumeChannel { Id = c.Id, Name = c.Name }).ToList();
        Hub.Apply(rebuild: false);
        RefreshHint();
        _ = PeekAsync(listChannels: false);
    }

    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        S.HoldSeconds = Math.Round(HoldSlider.Value, 1);
        S.VolumeTravelCm = Math.Round(TravelSlider.Value);
        S.ScrubSecondsPer10Cm = Math.Round(ScrubSlider.Value);
        RefreshLabels();
        SaveSoon(); // read live by the engine; saved to disk once the slider settles
    }
}
