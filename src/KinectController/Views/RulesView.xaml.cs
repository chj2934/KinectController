using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KinectController.Core;

namespace KinectController.Views;

public sealed class RuleRow : Observable
{
    private string _name = "", _sub = "";
    private double _opacity = 1;
    public required Rule Def { get; init; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Sub { get => _sub; set => Set(ref _sub, value); }
    public double Opacity { get => _opacity; set => Set(ref _opacity, value); }
}

/// <summary>An entry in a drop-down: an id (or null for "none") and the text to show.</summary>
public sealed record Choice(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class ActionRow
{
    public required ActionDef Action { get; init; }
    public required string Label { get; init; }
}

public partial class RulesView : UserControl, IPage
{
    private readonly ObservableCollection<RuleRow> _rows = new();
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private Rule? _r;
    private bool _loading;

    public RulesView()
    {
        InitializeComponent();
        List.ItemsSource = _rows;
        _saveSoon.Tick += (_, _) => { _saveSoon.Stop(); Hub.Apply(); };
    }

    public void Shown() => Reload(_r?.Id);

    public void Hidden()
    {
        if (_saveSoon.IsEnabled) { _saveSoon.Stop(); Hub.Apply(); }
    }

    public void Tick(LiveState state) { }

    private static string GestureName(string? id) => Hub.Config.Gestures.FirstOrDefault(g => g.Id == id)?.Name ?? "(no gesture chosen)";
    private static string TargetName(string? id) => Hub.Config.Targets.FirstOrDefault(t => t.Id == id)?.Name ?? "(no target chosen)";

    private static string Describe(Rule r)
    {
        string when = r.Trigger == TriggerKind.Gesture
            ? GestureName(r.GestureId) + (r.TargetId != null ? " at " + TargetName(r.TargetId) : "")
            : "Point at " + TargetName(r.TargetId) + r.Confirm switch
            {
                ConfirmKind.Snap => " + snap",
                ConfirmKind.Dwell => " + hold",
                _ => " + close hand",
            };
        string then = r.Actions.Count switch
        {
            0 => "nothing yet",
            1 => r.Actions[0].Describe(),
            _ => $"{r.Actions.Count} actions",
        };
        return $"{when}  →  {then}" + (r.Enabled ? "" : "  (off)");
    }

    private void Reload(string? selectId)
    {
        _loading = true;
        _rows.Clear();
        foreach (var r in Hub.Config.Rules) _rows.Add(new RuleRow { Def = r, Name = r.Name, Sub = Describe(r), Opacity = r.Enabled ? 1 : 0.55 });
        ListEmpty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
        List.SelectedItem = _rows.FirstOrDefault(r => r.Def.Id == selectId) ?? _rows.FirstOrDefault();
        if (List.SelectedItem == null) Load(null);
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        Load((List.SelectedItem as RuleRow)?.Def);
    }

    private void Load(Rule? r)
    {
        _r = r;
        Editor.Visibility = r != null ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = r != null ? Visibility.Collapsed : Visibility.Visible;
        if (r == null)
        {
            NoSelectionText.Text = Hub.Config.Gestures.Count == 0 && Hub.Config.Targets.Count == 0
                ? "Rules need something to react to. Teach a gesture on the Gestures screen, or add a target on the Targets screen, then come back and click “New rule”."
                : "Click “New rule” to choose what a gesture should do.";
            return;
        }

        _loading = true;
        NameBox.Text = r.Name;
        EnabledBox.IsChecked = r.Enabled;
        WhenGesture.IsChecked = r.Trigger == TriggerKind.Gesture;
        WhenPoint.IsChecked = r.Trigger == TriggerKind.Point;

        var gestures = Hub.Config.Gestures.Select(g => new Choice(g.Id, g.Name)).ToList();
        var targets = Hub.Config.Targets.Select(t => new Choice(t.Id, t.Name)).ToList();
        var aims = new List<Choice> { new(null, "anywhere (direction does not matter)") };
        aims.AddRange(targets);

        GestureBox.ItemsSource = gestures;
        GestureBox.SelectedItem = gestures.FirstOrDefault(c => c.Id == r.GestureId);
        AimBox.ItemsSource = aims;
        AimBox.SelectedItem = aims.FirstOrDefault(c => c.Id == r.TargetId) ?? aims[0];
        TargetBox.ItemsSource = targets;
        TargetBox.SelectedItem = targets.FirstOrDefault(c => c.Id == r.TargetId);
        ConfirmBox.SelectedIndex = (int)r.Confirm;
        CooldownSlider.Value = r.CooldownSeconds;
        RunResult.Text = "";
        _loading = false;
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (_r == null) return;
        bool gesture = _r.Trigger == TriggerKind.Gesture;
        GesturePanel.Visibility = gesture ? Visibility.Visible : Visibility.Collapsed;
        PointPanel.Visibility = gesture ? Visibility.Collapsed : Visibility.Visible;
        CooldownText.Text = $"{_r.CooldownSeconds:F1} s";

        string hint;
        if (gesture)
        {
            var g = Hub.Config.Gestures.FirstOrDefault(x => x.Id == _r.GestureId);
            var aim = Hub.Engine.Targets.FirstOrDefault(t => t.Def.Id == _r.TargetId);
            if (Hub.Config.Gestures.Count == 0) hint = "You have not taught any gestures yet. Record one on the Gestures screen first.";
            else if (g == null) hint = "Choose which gesture sets this rule off.";
            else if (!Hub.Store.Data(g.Id).Examples.Any(x => !x.Negative)) hint = $"“{g.Name}” has no demonstrations yet, so this rule cannot fire until you record some.";
            else if (_r.TargetId != null && aim is not { Placed: true }) hint = "That target has not been placed yet, so the rule cannot tell what you are aiming at.";
            else if (_r.TargetId != null) hint = $"Fires only when the gesture ends with your arm towards the {aim!.Def.Name} (within {Hub.Config.Settings.AimToleranceDeg:F0}°).";
            else hint = "Fires whichever way you are facing.";
        }
        else
        {
            var target = Hub.Engine.Targets.FirstOrDefault(t => t.Def.Id == _r.TargetId);
            if (Hub.Config.Targets.Count == 0) hint = "Add a target on the Targets screen first, so there is something to point at.";
            else if (target == null) hint = "Choose which target to point at.";
            else if (!target.Placed) hint = $"“{target.Def.Name}” has not been placed yet. Add a pointing sample on the Targets screen.";
            else hint = _r.Confirm switch
            {
                ConfirmKind.Snap => "Snaps are heard through the Kinect's microphones. If yours are missed, calibrate snap detection in Settings.",
                ConfirmKind.Dwell => $"Fires after you have pointed steadily for {Hub.Config.Settings.DwellSeconds:F1} s (adjustable in Settings).",
                _ => "Point with an open hand, then close it. Works best when your hand is clearly visible to the Kinect.",
            };
        }
        TriggerHint.Text = hint;

        Actions.ItemsSource = _r.Actions.Select(a => new ActionRow { Action = a, Label = a.Describe() }).ToList();
        ActionsEmpty.Visibility = _r.Actions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RunButton.IsEnabled = _r.Actions.Count > 0;

        if (List.SelectedItem is RuleRow row) { row.Name = _r.Name; row.Sub = Describe(_r); row.Opacity = _r.Enabled ? 1 : 0.55; }
    }

    private void Commit()
    {
        Hub.Apply();
        RefreshDetails();
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        var r = new Rule { Name = "New rule" };
        if (Hub.Config.Gestures.Count > 0)
        {
            r.GestureId = Hub.Config.Gestures[0].Id;
        }
        else if (Hub.Config.Targets.Count > 0)
        {
            r.Trigger = TriggerKind.Point;
            r.TargetId = Hub.Config.Targets[0].Id;
        }
        Hub.Config.Rules.Add(r);
        Hub.Apply();
        Reload(r.Id);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _r == null) return;
        _r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Unnamed rule" : NameBox.Text.Trim();
        if (List.SelectedItem is RuleRow row) row.Name = _r.Name;
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void OnEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_r == null) return;
        _r.Enabled = EnabledBox.IsChecked == true;
        Commit();
    }

    private void OnTriggerChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _r == null) return;
        var kind = WhenPoint.IsChecked == true ? TriggerKind.Point : TriggerKind.Gesture;
        if (kind == _r.Trigger) return;
        _r.Trigger = kind;
        // "Aimed at" and "pointed at" are different ideas, so do not carry the target across silently.
        _r.TargetId = kind == TriggerKind.Point ? Hub.Config.Targets.FirstOrDefault()?.Id : null;
        if (kind == TriggerKind.Gesture) _r.GestureId ??= Hub.Config.Gestures.FirstOrDefault()?.Id;
        Hub.Apply();
        Load(_r);
    }

    private void OnGestureChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _r == null || GestureBox.SelectedItem is not Choice c) return;
        _r.GestureId = c.Id;
        Commit();
    }

    private void OnAimChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _r == null || AimBox.SelectedItem is not Choice c) return;
        _r.TargetId = c.Id;
        Commit();
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _r == null || TargetBox.SelectedItem is not Choice c) return;
        _r.TargetId = c.Id;
        Commit();
    }

    private void OnConfirmChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _r == null || ConfirmBox.SelectedIndex < 0) return;
        _r.Confirm = (ConfirmKind)ConfirmBox.SelectedIndex;
        Commit();
    }

    private void OnCooldownChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _r == null) return;
        _r.CooldownSeconds = Math.Round(e.NewValue, 1);
        CooldownText.Text = $"{_r.CooldownSeconds:F1} s";
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    private void OnAddAction(object sender, RoutedEventArgs e)
    {
        if (_r == null) return;
        var kind = Enum.Parse<ActionKind>((string)((FrameworkElement)sender).Tag);
        var dialog = new ActionDialog(new ActionDef { Kind = kind }) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        _r.Actions.Add(dialog.Result);
        Commit();
    }

    private void OnEditAction(object sender, RoutedEventArgs e)
    {
        if (_r == null || ((FrameworkElement)sender).DataContext is not ActionRow row) return;
        var dialog = new ActionDialog(row.Action) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        int i = _r.Actions.IndexOf(row.Action);
        if (i >= 0) _r.Actions[i] = dialog.Result;
        Commit();
    }

    private void OnRemoveAction(object sender, RoutedEventArgs e)
    {
        if (_r == null || ((FrameworkElement)sender).DataContext is not ActionRow row) return;
        _r.Actions.Remove(row.Action);
        Commit();
    }

    private async void OnRunNow(object sender, RoutedEventArgs e)
    {
        if (_r == null) return;
        if (Hub.Demo)
        {
            RunResult.Text = "Demo mode never controls real devices.";
            RunResult.Foreground = (Brush)FindResource("Muted");
            return;
        }
        RunButton.IsEnabled = false;
        var results = new List<string>();
        bool ok = true;
        foreach (var a in _r.Actions.ToList())
        {
            try { results.Add(await Task.Run(() => Hub.Runner.ExecuteAsync(a))); }
            catch (Exception ex) { ok = false; results.Add(a.Describe() + " failed: " + ex.Message); }
        }
        RunResult.Text = string.Join("\n", results);
        RunResult.Foreground = (Brush)FindResource(ok ? "Good" : "Bad");
        RunButton.IsEnabled = true;
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_r == null) return;
        if (MessageBox.Show(Window.GetWindow(this)!, $"Delete the rule “{_r.Name}”?", "Delete rule",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        Hub.Config.Rules.Remove(_r);
        Hub.Apply();
        Reload(null);
    }
}
