using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;
using KinectController.Services;

namespace KinectController.Views;

/// <summary>Base for the small row objects the lists bind to.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class MeterRow : Observable
{
    private double _value;
    private bool _hot;
    private string _percent = "";
    public required string Id { get; init; }
    public required string Name { get; init; }
    public double Value { get => _value; set => Set(ref _value, value); }
    public bool Hot { get => _hot; set => Set(ref _hot, value); }
    public string Percent { get => _percent; set => Set(ref _percent, value); }
}

public sealed class LogRow : Observable
{
    private string _wrongLabel = "Not that gesture? Teach it to ignore this";
    private Visibility _wrongVisibility = Visibility.Collapsed;
    public required LogEntry Entry { get; init; }
    public required string Time { get; init; }
    public required string Text { get; init; }
    public required Brush Color { get; init; }
    public string WrongLabel { get => _wrongLabel; set => Set(ref _wrongLabel, value); }
    public Visibility WrongVisibility { get => _wrongVisibility; set => Set(ref _wrongVisibility, value); }
}

public partial class LiveView : UserControl, IPage
{
    private readonly ObservableCollection<LogRow> _log = new();
    private readonly ObservableCollection<MeterRow> _meters = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.4) };
    private int _ticks;

    public LiveView()
    {
        InitializeComponent();
        Log.ItemsSource = _log;
        Meters.ItemsSource = _meters;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };

        // Collect activity from the moment the app starts, whichever screen is showing.
        Hub.Engine.Logged += entry => Dispatcher.BeginInvoke(() => AddLog(entry));
    }

    public void Shown() { }
    public void Hidden() { }

    public void Tick(LiveState state)
    {
        Skeleton.State = state;
        Skeleton.Targets = Hub.Engine.Targets;
        Skeleton.SensorHeight = Hub.Sensor.SensorHeight;
        Skeleton.InvalidateVisual();
        Map.State = state;
        Map.Targets = Hub.Engine.Targets;
        Map.InvalidateVisual();

        if (++_ticks % 2 != 0) return; // text and meters at 15 Hz is plenty

        bool stale = Clock.Now - state.Time > 1.0 && !Hub.Demo;
        var body = stale ? null : state.Body;
        BodyChip.Text = body != null ? "Following you" + (state.Others.Count > 0 ? $" (+{state.Others.Count} other)" : "") : "Nobody in view";
        BodyChip.Foreground = (Brush)FindResource(body != null ? "Text" : "Muted");
        EmptyHint.Visibility = body == null ? Visibility.Visible : Visibility.Collapsed;
        if (body == null)
            EmptyHint.Text = Hub.Sensor.Available
                ? "Step in front of the Kinect.\nIt sees best from about 1 to 4 metres away."
                : Hub.Sensor.Status;

        string? lockedId = state.Pointing?.LockedId;
        var locked = lockedId == null ? null : Hub.Engine.Targets.FirstOrDefault(t => t.Def.Id == lockedId);
        PointChipBox.Visibility = locked != null ? Visibility.Visible : Visibility.Collapsed;
        if (locked != null) PointChip.Text = "Pointing at " + locked.Def.Name;
        ShowSlider(stale ? null : state.Slider);

        SyncMeters(state);

        // Snap meter: where the current sound level sits between the room's background and a clear snap.
        double span = Math.Max(20, Hub.Config.Settings.Snap.MinLevelDb + 14 - state.SnapFloorDb);
        SnapMeter.Value = (state.SnapLevelDb - state.SnapFloorDb) / span;
        SnapMeter.Mark = Math.Clamp((Hub.Config.Settings.Snap.MinLevelDb - state.SnapFloorDb) / span, 0, 1);
        bool justSnapped = state.Time - state.LastSnapTime < 0.35;
        SnapMeter.Hot = justSnapped;
        SnapDot.Fill = (Brush)FindResource(justSnapped ? "Good" : "Line");

        Headline.Text = Hub.Engine.Recorder != null || Hub.Engine.Capture != null ? "Recording in progress – rules are on hold" : "";
    }

    private void ShowSlider(SliderState? slider)
    {
        SliderChipBox.Visibility = slider != null ? Visibility.Visible : Visibility.Collapsed;
        if (slider == null) return;
        var fb = Hub.Media.Feedback;
        string text = slider.Phase == SliderPhase.Arming
            ? slider.WaitingForOpen ? "Open your hand to take the slider" : "Taking the slider…"
            : !Hub.Engine.Armed ? "Slider (paused: nothing changes)"
            : slider.Axis == SliderAxis.Volume ? "Volume " + (fb.VolumeText ?? "")
            : slider.Axis == SliderAxis.Scrub ? fb.Media != null ? $"{fb.Media.App} {MediaControl.Time(fb.Position)}" : "Moving through the song"
            : "Slider: up and down, or sideways";
        SliderChip.Text = text;
        SliderChip.Foreground = (Brush)FindResource(slider.Phase == SliderPhase.Active ? "Good" : slider.WaitingForOpen ? "Warn" : "Accent");
    }

    private void SyncMeters(LiveState state)
    {
        var meters = state.Meters;
        bool same = meters.Length == _meters.Count;
        for (int i = 0; same && i < meters.Length; i++) same = meters[i].Id == _meters[i].Id && meters[i].Name == _meters[i].Name;
        if (!same)
        {
            _meters.Clear();
            foreach (var m in meters) _meters.Add(new MeterRow { Id = m.Id, Name = m.Name });
        }
        for (int i = 0; i < meters.Length; i++)
        {
            int pct = ControllerEngine.MatchPercent(meters[i].Score, meters[i].Threshold);
            _meters[i].Value = pct / 100.0;
            _meters[i].Hot = pct >= 50;
            _meters[i].Percent = pct + "%";
        }
        NoGestures.Visibility = meters.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddLog(LogEntry entry)
    {
        string brush = entry.Kind switch
        {
            LogKind.Trigger => "Text",
            LogKind.Action => "Good",
            LogKind.Error => "Bad",
            _ => "Muted",
        };
        _log.Insert(0, new LogRow
        {
            Entry = entry, Time = entry.When.ToString("HH:mm:ss"), Text = entry.Text, Color = (Brush)FindResource(brush),
            WrongVisibility = entry.Window != null && entry.GestureId != null ? Visibility.Visible : Visibility.Collapsed,
        });
        while (_log.Count > 200) _log.RemoveAt(_log.Count - 1);
        LogEmpty.Visibility = Visibility.Collapsed;

        if (entry.Kind is LogKind.Trigger or LogKind.Error)
        {
            ToastText.Text = entry.Text;
            Toast.BorderBrush = (Brush)FindResource(entry.Kind == LogKind.Error ? "Bad" : "Good");
            Toast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
    }

    private void OnWrong(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not LogRow row || row.Entry.Window == null || row.Entry.GestureId == null) return;
        if (Hub.Config.Gestures.All(g => g.Id != row.Entry.GestureId)) return;
        Hub.Store.Data(row.Entry.GestureId).Examples.Add(row.Entry.Window);
        Hub.SaveGesture(row.Entry.GestureId);
        Hub.Apply();
        row.WrongLabel = "Noted – that movement will be ignored from now on";
        ((Button)sender).IsEnabled = false;
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        LogEmpty.Visibility = Visibility.Visible;
    }
}
