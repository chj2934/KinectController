using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Core.Recognition;

namespace KinectController.Views;

public sealed class TargetRow : Observable
{
    private string _name = "", _sub = "";
    public required TargetDef Def { get; init; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Sub { get => _sub; set => Set(ref _sub, value); }
}

public sealed class SampleRow
{
    public required PointSample Sample { get; init; }
    public required string Label { get; init; }
}

public partial class TargetsView : UserControl, IPage
{
    private readonly ObservableCollection<TargetRow> _rows = new();
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private TargetDef? _t;
    private TargetCapture? _cap;
    private bool _loading;

    public TargetsView()
    {
        InitializeComponent();
        List.ItemsSource = _rows;
        _saveSoon.Tick += (_, _) => { _saveSoon.Stop(); Hub.Apply(); RefreshDetails(); };
    }

    public void Shown() => Reload(_t?.Id);

    public void Hidden()
    {
        _cap?.Cancel();
        if (_saveSoon.IsEnabled) { _saveSoon.Stop(); Hub.Apply(); }
    }

    private TargetRuntime? Runtime => _t == null ? null : Hub.Engine.Targets.FirstOrDefault(t => t.Def.Id == _t.Id);

    private void Reload(string? selectId)
    {
        _loading = true;
        _rows.Clear();
        foreach (var t in Hub.Config.Targets) _rows.Add(new TargetRow { Def = t, Name = t.Name, Sub = Describe(t) });
        ListEmpty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
        List.SelectedItem = _rows.FirstOrDefault(r => r.Def.Id == selectId) ?? _rows.FirstOrDefault();
        if (List.SelectedItem == null) Load(null);
    }

    private static string Describe(TargetDef t) => t.Samples.Count switch
    {
        0 => "not placed yet",
        1 => "1 sample · add another",
        _ => $"{t.Samples.Count} samples",
    };

    private void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _cap?.Cancel();
        Load((List.SelectedItem as TargetRow)?.Def);
    }

    private void Load(TargetDef? t)
    {
        _t = t;
        Editor.Visibility = t != null ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = t != null ? Visibility.Collapsed : Visibility.Visible;
        if (t == null) return;
        _loading = true;
        NameBox.Text = t.Name;
        ToleranceSlider.Value = t.ToleranceDeg;
        DistanceSlider.Value = t.AssumedDistance;
        _loading = false;
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (_t == null) return;
        var rt = Runtime;
        Samples.ItemsSource = _t.Samples.Select((s, i) => new SampleRow
        {
            Sample = s,
            Label = $"Sample {i + 1}  ·  from {Where(s)}" + (rt?.OutlierIndex == i ? "  ·  ignored" : ""),
        }).ToList();
        Samples.Visibility = _t.Samples.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool single = rt is { Placed: true, Triangulated: false };
        DistancePanel.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        DistanceText.Text = $"{_t.AssumedDistance:F1} m";
        ToleranceText.Text = $"within {_t.ToleranceDeg:F0}°";

        StatusText.Text = rt switch
        {
            null or { Placed: false } => "Not placed yet. Press Add, stand where you would normally be, point at the real object and hold still until you hear the double beep.",
            { Triangulated: false } when _t.Samples.Count == 1 => "Placed along one line of sight, which works from where you stood. Add a second sample from a different spot (a step or two to the side) so it works from anywhere in the room.",
            { Diverging: true } => "These samples point in different directions and never meet, so only the first is being used. Were you pointing at the same thing each time? Remove the wrong one and redo it.",
            { Triangulated: false } => "These samples were taken from almost the same spot, so the distance is still a guess. Add one from a step or two to the side.",
            { OutlierIndex: >= 0 } => $"Placed from the samples that agree (within {Math.Max(1, rt.SpreadMetres * 100):F0} cm). Sample {rt.OutlierIndex + 1} points somewhere else and is being ignored; remove it and redo it.",
            _ when rt.SpreadMetres > TargetRuntime.LooseSpread => $"Placed, but your pointing lines miss each other by about {rt.SpreadMetres * 100:F0} cm. It will work better if you remove the odd one out and redo it, holding steadier.",
            _ => $"Placed. Your pointing lines meet within {Math.Max(1, rt.SpreadMetres * 100):F0} cm of each other.",
        };

        if (List.SelectedItem is TargetRow row) { row.Name = _t.Name; row.Sub = Describe(_t); }
        CaptureButton.Content = _cap != null ? "Cancel" : "Add";
    }

    private static string Where(PointSample s) => $"{s.Head[2]:F1} m away";

    private void OnNew(object sender, RoutedEventArgs e)
    {
        var t = new TargetDef { Name = "New target" };
        Hub.Config.Targets.Add(t);
        Hub.Apply();
        Reload(t.Id);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _t == null) return;
        _t.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Unnamed target" : NameBox.Text.Trim();
        if (List.SelectedItem is TargetRow row) row.Name = _t.Name;
        SaveSoon();
    }

    private void OnToleranceChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _t == null) return;
        _t.ToleranceDeg = Math.Round(e.NewValue); // read live by the pointing tracker
        ToleranceText.Text = $"within {_t.ToleranceDeg:F0}°";
        SaveSoon();
    }

    private void OnDistanceChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _t == null) return;
        _t.AssumedDistance = Math.Round(e.NewValue, 1);
        DistanceText.Text = $"{_t.AssumedDistance:F1} m";
        SaveSoon();
    }

    private void SaveSoon()
    {
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void OnCapture(object sender, RoutedEventArgs e)
    {
        if (_t == null) return;
        if (_cap != null)
        {
            _cap.Cancel();
            return;
        }
        var cap = Hub.Engine.StartCapture();
        _cap = cap;
        cap.Changed += () => Dispatcher.BeginInvoke(() => OnCaptureChanged(cap));
        RefreshDetails();
    }

    private void OnCaptureChanged(TargetCapture cap)
    {
        if (!ReferenceEquals(cap, _cap) || cap.Active) return;
        _cap = null;
        if (_t != null && cap.Result != null)
        {
            _t.Samples.Add(cap.Result);
            Hub.Apply();
        }
        RefreshDetails();
    }

    private void OnRemoveSample(object sender, RoutedEventArgs e)
    {
        if (_t == null || ((FrameworkElement)sender).DataContext is not SampleRow row) return;
        _t.Samples.Remove(row.Sample);
        Hub.Apply();
        RefreshDetails();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_t == null) return;
        int rules = Hub.Config.Rules.Count(r => r.TargetId == _t.Id);
        string extra = rules > 0 ? $"\n\n{rules} rule{(rules == 1 ? " uses" : "s use")} it and will need a new target." : "";
        if (MessageBox.Show(Window.GetWindow(this)!, $"Delete the target “{_t.Name}”?{extra}", "Delete target",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _cap?.Cancel();
        // A point rule without its target can never fire; a gesture rule would silently become "any direction". Switch both off.
        foreach (var r in Hub.Config.Rules.Where(r => r.TargetId == _t.Id)) { r.TargetId = null; r.Enabled = false; }
        Hub.Config.Targets.Remove(_t);
        Hub.Apply();
        Reload(null);
    }

    public void Tick(LiveState state)
    {
        if (_t == null) return;
        Map.State = state;
        Map.Targets = Hub.Engine.Targets;
        Map.SelectedId = _t.Id;
        Map.RayModel = Hub.Config.Settings.PointingModel;
        Map.InvalidateVisual();
        Skeleton.State = state;
        Skeleton.Targets = Hub.Engine.Targets;
        Skeleton.SensorHeight = Hub.Sensor.SensorHeight;
        Skeleton.InvalidateVisual();

        var rt = Runtime;
        var ps = state.Pointing;
        if (rt is not { Placed: true })
        {
            AimText.Text = "Once it is placed, point at it here to check it is picked up.";
            AimText.Foreground = (Brush)FindResource("Muted");
        }
        else if (ps?.LockedId == _t.Id)
        {
            AimText.Text = $"✓ You are pointing at it ({ps.AngleDeg:F0}° off centre).";
            AimText.Foreground = (Brush)FindResource("Good");
        }
        else if (ps != null && (ps.RightValid || ps.LeftValid))
        {
            float best = 180f;
            if (ps.RightValid) best = MathF.Min(best, Geo.AngleDeg(ps.RightRay.Dir, rt.Position - ps.RightRay.Origin));
            if (ps.LeftValid) best = MathF.Min(best, Geo.AngleDeg(ps.LeftRay.Dir, rt.Position - ps.LeftRay.Origin));
            AimText.Text = $"Your arm is {best:F0}° away from it (needs to be within {_t.ToleranceDeg:F0}°).";
            AimText.Foreground = (Brush)FindResource("Text");
        }
        else
        {
            AimText.Text = "Raise an arm and point at it.";
            AimText.Foreground = (Brush)FindResource("Muted");
        }

        var cap = _cap;
        if (cap == null)
        {
            Overlay.Visibility = Visibility.Collapsed;
            return;
        }
        var (big, sub) = cap.Phase switch
        {
            CapPhase.Countdown => (Math.Ceiling(cap.SecondsLeft).ToString("F0"), "Go and stand where you would normally point from"),
            CapPhase.Aim when cap.ArmRaised => ("Hold steady", "Keep pointing at it without moving"),
            CapPhase.Aim => ("Point at it", $"Stretch your arm out towards the real {_t.Name}"),
            CapPhase.Averaging => ("Hold steady", "Measuring…"),
            _ => ("✓", "Got it"),
        };
        OverlayBig.Text = big;
        OverlayBig.FontSize = big.Length > 3 ? 44 : 72;
        OverlaySub.Text = sub;
        OverlayProgress.Value = cap.Phase == CapPhase.Averaging ? cap.Progress : 0;
        OverlayProgress.Visibility = cap.Phase == CapPhase.Averaging ? Visibility.Visible : Visibility.Hidden;
        Overlay.Visibility = Visibility.Visible;
    }
}
