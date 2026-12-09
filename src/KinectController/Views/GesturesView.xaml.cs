using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Core.Recognition;

namespace KinectController.Views;

public sealed class GestureRow : Observable
{
    private string _name = "", _sub = "";
    public required GestureDef Def { get; init; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Sub { get => _sub; set => Set(ref _sub, value); }
}

public sealed class ExampleRow
{
    public required GestureExample Example { get; init; }
    public required string Label { get; init; }
    public string Note { get; init; } = "";
    public Brush? NoteBrush { get; init; }
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public partial class GesturesView : UserControl, IPage
{
    private readonly ObservableCollection<GestureRow> _rows = new();
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private GestureDef? _g;
    private GestureRecorder? _rec;
    private GestureExample? _replay;
    private double _replayStart;
    private bool _loading;

    public GesturesView()
    {
        InitializeComponent();
        List.ItemsSource = _rows;
        _saveSoon.Tick += (_, _) => { _saveSoon.Stop(); Hub.Apply(rebuild: false); };
    }

    public void Shown() => Reload(_g?.Id);

    public void Hidden()
    {
        _rec?.Cancel();
        if (_saveSoon.IsEnabled) { _saveSoon.Stop(); Hub.Apply(rebuild: false); }
    }

    private GestureModel? Model => _g == null ? null : Hub.Engine.Models.FirstOrDefault(m => m.Def.Id == _g.Id);

    private void Reload(string? selectId)
    {
        _loading = true;
        _rows.Clear();
        foreach (var g in Hub.Config.Gestures) _rows.Add(new GestureRow { Def = g, Name = g.Name, Sub = Describe(g) });
        ListEmpty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
        List.SelectedItem = _rows.FirstOrDefault(r => r.Def.Id == selectId) ?? _rows.FirstOrDefault();
        if (List.SelectedItem == null) Load(null);
    }

    private static string Describe(GestureDef g)
    {
        int n = Hub.Store.Data(g.Id).Examples.Count(e => !e.Negative);
        string kind = g.Kind == GestureKind.Pose ? "pose" : "movement";
        string taught = n == 0 ? "not taught yet" : n == 1 ? "1 demonstration" : $"{n} demonstrations";
        return $"{kind} · {taught}" + (g.Enabled ? "" : " · off");
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _rec?.Cancel();
        Load((List.SelectedItem as GestureRow)?.Def);
    }

    private void Load(GestureDef? g)
    {
        _g = g;
        _replay = null;
        Editor.Visibility = g != null ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = g != null ? Visibility.Collapsed : Visibility.Visible;
        if (g == null) return;

        _loading = true;
        NameBox.Text = g.Name;
        KindMotion.IsChecked = g.Kind == GestureKind.Motion;
        KindPose.IsChecked = g.Kind == GestureKind.Pose;
        HandsBox.SelectedIndex = (int)g.Hands;
        MirrorBox.IsChecked = g.Mirror;
        SensitivitySlider.Value = g.Sensitivity;
        HoldSlider.Value = g.HoldSeconds;
        EnabledBox.IsChecked = g.Enabled;
        _loading = false;
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (_g == null) return;
        var data = Hub.Store.Data(_g.Id);
        var positives = data.Examples.Where(x => !x.Negative).ToList();
        int negatives = data.Examples.Count - positives.Count;

        var model = Model;
        _loading = true;
        Examples.ItemsSource = positives.Select((x, i) =>
        {
            TakeInfo? info = null;
            model?.Takes.TryGetValue(x, out info);
            string note = info == null ? ""
                : x.FrameCount < GestureTrainer.MinFrames ? "too short to use"
                : !info.Used ? "looks different from the others – not used"
                : info.OtherSide ? "done on the other side" : "";
            // How closely this take resembles the others, on the same scale as the live match meter.
            string alike = model != null && info is { Used: true } && !float.IsInfinity(info.Nearest) && positives.Count > 1
                ? $"  ·  {ControllerEngine.MatchPercent(info.Nearest, model.Threshold)}% like the others" : "";
            return new ExampleRow
            {
                Example = x,
                Label = $"Demonstration {i + 1}  ·  {x.Duration:F1} s{alike}",
                Note = note,
                NoteBrush = (Brush)FindResource(info is { Used: false } ? "Warn" : "Muted"),
            };
        }).ToList();
        _loading = false;

        ExamplesEmpty.Visibility = positives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Examples.Visibility = positives.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NegativesPanel.Visibility = negatives > 0 ? Visibility.Visible : Visibility.Collapsed;
        NegativesText.Text = negatives == 1 ? "1 movement marked as “not this”" : $"{negatives} movements marked as “not this”";
        HoldPanel.Visibility = _g.Kind == GestureKind.Pose ? Visibility.Visible : Visibility.Collapsed;
        SensitivityText.Text = _g.Sensitivity < 0.85 ? "stricter than learned" : _g.Sensitivity > 1.15 ? "more forgiving than learned" : "as learned";
        HoldText.Text = $"{_g.HoldSeconds:F1} s";

        if (model == null || !model.Usable)
        {
            FocusText.Text = "";
            InfoText.Text = "Not taught yet, so it cannot be recognised.";
            InfoText.Foreground = (Brush)FindResource("Muted");
        }
        else
        {
            FocusText.Text = $"Watching {model.FocusText}. The rest of your body is ignored."
                             + (model.ShownBothSides ? " You showed it on both sides, so either side works." : "");
            int n = model.ExampleCount, used = model.UsedCount;
            string agree = model.Inconsistent
                ? "Your demonstrations differ a lot from each other, so the match has to be lenient and may trigger by mistake. Record them again, doing the movement the same way each time."
                : used < n ? $"{used} of {n} demonstrations agree with each other; the rest look different and are left out."
                : n >= 2 ? $"All {n} demonstrations agree with each other." : "Learned from 1 demonstration.";
            InfoText.Text = agree + (used < 3 ? " Record at least 3 that agree for it to be reliable, ideally from the spots and postures you will really use." : "");
            InfoText.Foreground = (Brush)FindResource(model.Inconsistent ? "Warn" : "Muted");
        }

        if (List.SelectedItem is GestureRow row) { row.Name = _g.Name; row.Sub = Describe(_g); }
        RecordButton.Content = _rec != null ? "Stop" : positives.Count == 0 ? "Record" : "Record more";
    }

    // ---- editing ----

    private void OnNew(object sender, RoutedEventArgs e)
    {
        var g = new GestureDef { Name = "New gesture" };
        Hub.Config.Gestures.Add(g);
        Hub.Apply();
        Reload(g.Id);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _g == null) return;
        _g.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Unnamed gesture" : NameBox.Text.Trim();
        if (List.SelectedItem is GestureRow row) row.Name = _g.Name;
        SaveSoon();
    }

    private void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _g == null) return;
        var kind = KindPose.IsChecked == true ? GestureKind.Pose : GestureKind.Motion;
        if (kind == _g.Kind) return;
        _g.Kind = kind;
        Hub.Apply();
        RefreshDetails();
    }

    private void OnHandsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _g == null || HandsBox.SelectedIndex < 0) return;
        _g.Hands = (HandsMode)HandsBox.SelectedIndex;
        Hub.Apply();
        RefreshDetails();
    }

    private void OnMirrorChanged(object sender, RoutedEventArgs e)
    {
        if (_g == null) return;
        _g.Mirror = MirrorBox.IsChecked == true;
        Hub.Apply();
        RefreshDetails();
    }

    private void OnEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_g == null) return;
        _g.Enabled = EnabledBox.IsChecked == true;
        Hub.Apply(rebuild: false);
        RefreshDetails();
    }

    private void OnSensitivityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _g == null) return;
        _g.Sensitivity = Math.Round(e.NewValue, 2); // read live by the recogniser; no re-learning needed
        SensitivityText.Text = _g.Sensitivity < 0.85 ? "stricter than learned" : _g.Sensitivity > 1.15 ? "more forgiving than learned" : "as learned";
        SaveSoon();
    }

    private void OnHoldChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _g == null) return;
        _g.HoldSeconds = Math.Round(e.NewValue, 1);
        HoldText.Text = $"{_g.HoldSeconds:F1} s";
        SaveSoon();
    }

    private void SaveSoon()
    {
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_g == null) return;
        int rules = Hub.Config.Rules.Count(r => r.GestureId == _g.Id);
        string extra = rules > 0 ? $"\n\n{rules} rule{(rules == 1 ? " uses" : "s use")} it and will stop working until you pick another gesture for {(rules == 1 ? "it" : "them")}." : "";
        if (MessageBox.Show(Window.GetWindow(this)!, $"Delete “{_g.Name}” and its recordings?{extra}", "Delete gesture",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _rec?.Cancel();
        foreach (var r in Hub.Config.Rules.Where(r => r.GestureId == _g.Id)) r.GestureId = null;
        Hub.Config.Gestures.Remove(_g);
        Hub.Store.DeleteData(_g.Id);
        Hub.Apply();
        Reload(null);
    }

    // ---- demonstrations ----

    private void OnRecord(object sender, RoutedEventArgs e)
    {
        if (_g == null) return;
        if (_rec != null)
        {
            _rec.Finish(); // keep what has been captured so far
            return;
        }
        _replay = null;
        var rec = Hub.Engine.StartRecording(_g.Kind);
        _rec = rec;
        rec.Changed += () => Dispatcher.BeginInvoke(() => OnRecorderChanged(rec));
        RefreshDetails();
    }

    private void OnRecorderChanged(GestureRecorder rec)
    {
        if (!ReferenceEquals(rec, _rec) || rec.Active) return;
        // Finished or cancelled: keep whatever was captured.
        _rec = null;
        if (_g != null && rec.Examples.Count > 0)
        {
            Hub.Store.Data(_g.Id).Examples.AddRange(rec.Examples);
            Hub.SaveGesture(_g.Id);
            Hub.Apply();
        }
        RefreshDetails();
    }

    private void OnExampleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _rec != null) return;
        _replay = (Examples.SelectedItem as ExampleRow)?.Example;
        _replayStart = Services.Clock.Now;
    }

    private void OnBackToLive(object sender, RoutedEventArgs e)
    {
        _replay = null;
        Examples.SelectedItem = null;
    }

    private void OnRemoveExample(object sender, RoutedEventArgs e)
    {
        if (_g == null || ((FrameworkElement)sender).DataContext is not ExampleRow row) return;
        Hub.Store.Data(_g.Id).Examples.Remove(row.Example);
        if (ReferenceEquals(_replay, row.Example)) _replay = null;
        Hub.SaveGesture(_g.Id);
        Hub.Apply();
        RefreshDetails();
    }

    private void OnForgetNegatives(object sender, RoutedEventArgs e)
    {
        if (_g == null) return;
        Hub.Store.Data(_g.Id).Examples.RemoveAll(x => x.Negative);
        Hub.SaveGesture(_g.Id);
        Hub.Apply();
        RefreshDetails();
    }

    // ---- drawing ----

    public void Tick(LiveState state)
    {
        if (_g == null) return;

        var replay = _rec == null ? _replay : null;
        if (replay != null && replay.FrameCount > 0)
        {
            // Loop the recording at its own speed, pausing briefly on the last frame.
            double length = replay.Duration + 0.7;
            double t = (Services.Clock.Now - _replayStart) % length;
            int i = 0;
            while (i < replay.FrameCount - 1 && replay.Times[i + 1] - replay.Times[0] <= t) i++;
            Skeleton.Playback = replay.Frame(i);
            Skeleton.Highlight = Model?.Focus;
            ViewCaption.Text = "Replaying " + ((Examples.SelectedItem as ExampleRow)?.Label.Split('·')[0].Trim().ToLowerInvariant() ?? "demonstration");
        }
        else
        {
            Skeleton.Playback = null;
            Skeleton.State = state;
            Skeleton.Targets = null;
            Skeleton.Highlight = Model?.Focus;
            Skeleton.SensorHeight = Hub.Sensor.SensorHeight;
            ViewCaption.Text = state.Body != null ? "Live" : "Live – nobody in view";
        }
        BackToLive.Visibility = replay != null ? Visibility.Visible : Visibility.Collapsed;
        Skeleton.InvalidateVisual();

        var meter = state.Meters.FirstOrDefault(m => m.Id == _g.Id);
        int pct = meter.Id == null ? 0 : ControllerEngine.MatchPercent(meter.Score, meter.Threshold);
        MatchMeter.Value = pct / 100.0;
        MatchMeter.Hot = pct >= 50;
        MatchText.Text = pct + "%";

        UpdateOverlay();
    }

    private void UpdateOverlay()
    {
        var rec = _rec;
        if (rec == null)
        {
            Overlay.Visibility = Visibility.Collapsed;
            return;
        }
        bool pose = _g?.Kind == GestureKind.Pose;
        var (big, sub) = rec.Phase switch
        {
            RecPhase.Countdown => (Math.Ceiling(rec.SecondsLeft).ToString("F0"), "Get to where the Kinect can see you"),
            RecPhase.Settle when !rec.BodyVisible => ("Step into view", "The Kinect cannot see you yet"),
            RecPhase.Settle => (pose ? "Strike the pose" : "Stand still", pose ? "Get into the pose and hold it steady" : "Relax and wait for the beep"),
            RecPhase.WaitMotion => ("Go!", "Do the gesture now, then hold still at the end until the beep"),
            RecPhase.Capturing => (pose ? "Hold it…" : "Recording…", pose ? "Keep still" : "Hold still for a second when you are done"),
            RecPhase.Captured => ("✓", rec.Done < rec.Total ? "Got it. Relax, then wait for the next beep." : "Got it."),
            _ => ("Done", ""),
        };
        OverlayBig.Text = big;
        OverlayBig.FontSize = big.Length > 3 ? 54 : 96;
        OverlayBig.Foreground = (Brush)FindResource(rec.Phase is RecPhase.WaitMotion or RecPhase.Captured ? "Good" : rec.Phase == RecPhase.Capturing ? "Bad" : "Text");
        OverlaySub.Text = sub;
        OverlayCount.Text = $"{rec.Done} of {rec.Total} recorded  ·  press Stop to finish early";
        Overlay.Visibility = Visibility.Visible;
    }
}
