using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using KinectController.Core;
using KinectController.Core.Actions;

namespace KinectController.Views;

public static class Chrome
{
    /// <summary>Gives a window a dark title bar to match the rest of the app.</summary>
    public static void Dark(Window window)
    {
        int dark = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

public partial class ActionDialog : Window
{
    private sealed record HueItem(HueResource Resource)
    {
        public override string ToString() => Resource.Type == "scene" ? Resource.Name + "   (scene)" : Resource.Name;
    }

    private readonly ActionDef _original;

    // Voicemeeter: the buttons, and what each input is called.
    private VoicemeeterRouting? _vm;
    private string[] _stripNames = Array.Empty<string>();
    private readonly List<Action> _repaint = new();

    /// <summary>The edited action; valid once the dialog returned true.</summary>
    public ActionDef Result { get; private set; }

    public ActionDialog(ActionDef action)
    {
        InitializeComponent();
        Icon = App.WindowIcon;
        _original = action;
        Result = ConfigStore.Clone(action);

        switch (action.Kind)
        {
            case ActionKind.Voicemeeter:
                Heading.Text = "Change Voicemeeter";
                VmPanel.Visibility = Visibility.Visible;
                Width = 700;
                Loaded += async (_, _) => await LoadVoicemeeterAsync();
                break;
            case ActionKind.Hue:
                Heading.Text = "Control a Hue light";
                HuePanel.Visibility = Visibility.Visible;
                HueCommandBox.SelectedIndex = action.HueCommand switch { HueCommand.On => 1, HueCommand.Off => 2, _ => 0 };
                HueBrightBox.IsChecked = action.Brightness != null;
                HueBright.Value = action.Brightness ?? 100;
                RefreshHueControls();
                Loaded += async (_, _) => await LoadHueAsync();
                break;
            case ActionKind.Keys:
                Heading.Text = "Press a key";
                KeysPanel.Visibility = Visibility.Visible;
                KeysBox.Text = action.Keys ?? "";
                break;
            case ActionKind.Run:
                Heading.Text = "Open a program";
                RunPanel.Visibility = Visibility.Visible;
                RunPath.Text = action.Path ?? "";
                RunArgs.Text = action.Args ?? "";
                break;
            default:
                Heading.Text = "Send a web request";
                HttpPanel.Visibility = Visibility.Visible;
                HttpMethod.SelectedIndex = (action.Method ?? "POST").ToUpperInvariant() switch { "GET" => 1, "PUT" => 2, _ => 0 };
                HttpUrl.Text = action.Url ?? "";
                HttpHeaders.Text = action.Headers ?? "";
                HttpBody.Text = action.Body ?? "";
                break;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Chrome.Dark(this);
    }

    private void Say(string text, bool good)
    {
        Message.Text = text;
        Message.Foreground = (Brush)FindResource(good ? "Good" : "Bad");
        Message.Visibility = Visibility.Visible;
    }

    /// <summary>Reads the form into an action, or explains what is missing and returns null.</summary>
    private ActionDef? Build()
    {
        var a = new ActionDef { Kind = _original.Kind };
        try
        {
            switch (a.Kind)
            {
                case ActionKind.Voicemeeter:
                    if (_vm == null) throw new FormatException("Still asking Voicemeeter for its inputs and outputs. Try again in a moment.");
                    var other = VoicemeeterClient.Parse(VmOther.Text);
                    _vm.Other.Clear();
                    _vm.Other.AddRange(other);
                    _vm.Restart = VmRestart.IsChecked == true;
                    if (_vm.IsEmpty) throw new FormatException("Click at least one button, or switch on the restart.");
                    a.Script = _vm.ToScript();
                    a.Summary = _vm.Describe(_stripNames);
                    break;

                case ActionKind.Hue:
                    if (HueBox.SelectedItem is not HueItem item) throw new FormatException("Choose a light, room or scene.");
                    a.HueType = item.Resource.Type;
                    a.HueId = item.Resource.Id;
                    a.HueName = item.Resource.Name;
                    a.HueCommand = item.Resource.Type == "scene" ? HueCommand.Scene : HueCommandBox.SelectedIndex switch { 1 => HueCommand.On, 2 => HueCommand.Off, _ => HueCommand.Toggle };
                    a.Brightness = HueBrightBox.IsChecked == true && a.HueCommand is HueCommand.On or HueCommand.Toggle ? (int)HueBright.Value : null;
                    break;

                case ActionKind.Keys:
                    KeySender.Parse(KeysBox.Text);
                    a.Keys = KeysBox.Text.Trim();
                    break;

                case ActionKind.Run:
                    if (string.IsNullOrWhiteSpace(RunPath.Text)) throw new FormatException("Choose what to open.");
                    a.Path = RunPath.Text.Trim().Trim('"');
                    a.Args = string.IsNullOrWhiteSpace(RunArgs.Text) ? null : RunArgs.Text.Trim();
                    break;

                default:
                    if (!Uri.TryCreate(HttpUrl.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                        throw new FormatException("Enter a full web address starting with http:// or https://.");
                    a.Url = HttpUrl.Text.Trim();
                    a.Method = ((ComboBoxItem)HttpMethod.SelectedItem).Content.ToString()!;
                    a.Headers = string.IsNullOrWhiteSpace(HttpHeaders.Text) ? null : HttpHeaders.Text.Trim();
                    a.Body = string.IsNullOrWhiteSpace(HttpBody.Text) ? null : HttpBody.Text;
                    break;
            }
        }
        catch (Exception e) when (e is FormatException or VoicemeeterException)
        {
            Say(e.Message, false);
            return null;
        }
        return a;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var a = Build();
        if (a == null) return;
        Result = a;
        DialogResult = true;
    }

    private async void OnTry(object sender, RoutedEventArgs e)
    {
        var a = Build();
        if (a == null) return;
        if (Hub.Demo)
        {
            Say("Demo mode never controls real devices.", false);
            return;
        }
        TryButton.IsEnabled = false;
        try
        {
            Say(await Task.Run(() => Hub.Runner.ExecuteAsync(a)), true);
        }
        catch (Exception ex)
        {
            Say(ex.Message, false);
        }
        TryButton.IsEnabled = true;
    }

    // ---- Voicemeeter ----

    /// <summary>Lays the buttons out like the Voicemeeter that is running (Potato's layout if it is not) and fills them in from the action.</summary>
    private async Task LoadVoicemeeterAsync()
    {
        VoicemeeterInfo? info = null;
        string? problem = null;
        try
        {
            info = await Task.Run(() => Hub.Runner.Voicemeeter.GetInfo());
        }
        catch (VoicemeeterException ex)
        {
            problem = ex.Message;
        }

        string[] buses;
        bool[] hardware;
        string[] stripTips, busTips;
        if (info != null)
        {
            buses = info.Buses.Select(b => b.Name).ToArray();
            hardware = info.Strips.Select(s => s.Physical).ToArray();
            _stripNames = info.Strips.Select(s => s.Name).ToArray();
            int virtualIndex = 0;
            stripTips = info.Strips.Select(s =>
            {
                string what = !string.IsNullOrWhiteSpace(s.Label) ? s.Label
                    : s.Physical ? s.Device
                    : virtualIndex < VoicemeeterClient.VirtualInputDevices.Length ? VoicemeeterClient.VirtualInputDevices[virtualIndex] : "";
                if (!s.Physical) virtualIndex++;
                return what;
            }).ToArray();
            busTips = info.Buses.Select(b => !string.IsNullOrWhiteSpace(b.Label) ? b.Label : b.Device).ToArray();
            VmStatus.Text = "";
        }
        else
        {
            buses = VoicemeeterRouting.PotatoBuses;
            hardware = Enumerable.Range(0, VoicemeeterRouting.PotatoStrips).Select(i => i < VoicemeeterRouting.PotatoHardwareStrips).ToArray();
            _stripNames = Enumerable.Range(0, VoicemeeterRouting.PotatoStrips)
                .Select(i => hardware[i] ? $"Input {i + 1}" : $"Virtual input {i - VoicemeeterRouting.PotatoHardwareStrips + 1}").ToArray();
            stripTips = new string[_stripNames.Length];
            busTips = new string[buses.Length];
            VmStatus.Text = problem + " The buttons follow Voicemeeter Potato's layout.";
            VmStatus.Foreground = (Brush)FindResource("Warn");
        }

        _vm = VoicemeeterRouting.FromScript(_original.Script, _stripNames.Length, buses);
        BuildGrid(hardware, stripTips, busTips);
        VmRestart.IsChecked = _vm.Restart;
        VmOther.Text = string.Join("; ", _vm.Other.Select(o => $"{o.Name}={o.Value}"));
        if (_vm.Other.Count > 0) ShowOther(true);

        var devices = buses.Select((b, i) => string.IsNullOrWhiteSpace(busTips[i]) ? null : $"{b} {busTips[i]}").Where(d => d != null).ToList();
        VmDevices.Text = devices.Count > 0 ? "Outputs: " + string.Join("  ·  ", devices) : "";
        RefreshVmSummary();
    }

    private void BuildGrid(bool[] hardware, string[] stripTips, string[] busTips)
    {
        var vm = _vm!;
        int buses = vm.Buses.Count, muteColumn = buses + 2;
        VmGrid.Children.Clear();
        VmGrid.RowDefinitions.Clear();
        VmGrid.ColumnDefinitions.Clear();
        _repaint.Clear();

        VmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int b = 0; b < buses; b++) VmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        VmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        VmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        int row = -1;
        void Row(double height = 0)
        {
            VmGrid.RowDefinitions.Add(new RowDefinition { Height = height > 0 ? new GridLength(height) : GridLength.Auto });
            row++;
        }
        void Put(UIElement e, int column)
        {
            Grid.SetRow(e, row);
            Grid.SetColumn(e, column);
            VmGrid.Children.Add(e);
        }

        Row();
        for (int b = 0; b < buses; b++) Put(Label(vm.Buses[b], busTips[b], center: true), 1 + b);
        Put(Label("Mute", "Mutes the input", center: true), muteColumn);

        for (int i = 0; i < vm.Strips; i++)
        {
            if (i > 0 && hardware[i - 1] && !hardware[i]) Row(8); // a little space between hardware and virtual inputs
            Row();
            int strip = i;
            string name = _stripNames[i];
            Put(Label(name, stripTips[i]), 0);
            for (int b = 0; b < buses; b++)
            {
                int bus = b;
                Put(Cell(() => vm.Route[strip, bus], v => vm.Route[strip, bus] = v, $"{name} plays through {vm.Buses[b]}"), 1 + b);
            }
            Put(Cell(() => vm.StripMute[strip], v => vm.StripMute[strip] = v, $"{name} muted"), muteColumn);
        }

        Row(10);
        Row();
        Put(Label("Mute output", "Mutes the output itself, whatever plays into it"), 0);
        for (int b = 0; b < buses; b++)
        {
            int bus = b;
            Put(Cell(() => vm.BusMute[bus], v => vm.BusMute[bus] = v, $"Output {vm.Buses[b]} muted"), 1 + b);
        }
    }

    private TextBlock Label(string text, string? tip, bool center = false) => new()
    {
        Text = text,
        ToolTip = string.IsNullOrWhiteSpace(tip) ? null : tip,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = center ? HorizontalAlignment.Center : HorizontalAlignment.Left,
        Margin = center ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 14, 0),
        Foreground = (Brush)FindResource(center ? "Muted" : "Text"),
        FontSize = center ? 12 : 13,
    };

    /// <summary>One button: each click moves on through on, off, flip and leave alone; right-click clears it.</summary>
    private Button Cell(Func<VmSwitch> get, Action<VmSwitch> set, string what)
    {
        var cell = new Button { Style = (Style)FindResource("VmCell") };
        void Paint()
        {
            var s = get();
            var (word, back, edge, fore) = s switch
            {
                VmSwitch.On => ("on", "Good", "Good", null),
                VmSwitch.Off => ("off", null, "Bad", "Bad"),
                VmSwitch.Flip => ("flip", "AccentSoft", "Accent", "Text"),
                _ => ("", "Input", "Line", "Muted"),
            };
            cell.Content = word;
            cell.Background = back == null ? OffBack : (Brush)FindResource(back);
            cell.BorderBrush = (Brush)FindResource(edge);
            cell.Foreground = fore == null ? OnText : (Brush)FindResource(fore);
            cell.ToolTip = $"{what}: {(s == VmSwitch.Leave ? "left as it is" : VoicemeeterRouting.Word(s))}";
        }
        cell.Click += (_, _) =>
        {
            set(get() switch { VmSwitch.Leave => VmSwitch.On, VmSwitch.On => VmSwitch.Off, VmSwitch.Off => VmSwitch.Flip, _ => VmSwitch.Leave });
            Paint();
            RefreshVmSummary();
        };
        cell.MouseRightButtonUp += (_, e) =>
        {
            set(VmSwitch.Leave);
            Paint();
            RefreshVmSummary();
            e.Handled = true;
        };
        _repaint.Add(Paint);
        Paint();
        return cell;
    }

    private static readonly Brush OffBack = Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x1E, 0x25)));
    private static readonly Brush OnText = Frozen(new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)));

    private static Brush Frozen(Brush b)
    {
        b.Freeze();
        return b;
    }

    private void RefreshVmSummary()
    {
        if (_vm == null) return;
        try
        {
            _vm.Other.Clear();
            _vm.Other.AddRange(VoicemeeterClient.Parse(VmOther.Text));
        }
        catch (VoicemeeterException)
        {
            // still being typed; checked properly on Save
        }
        _vm.Restart = VmRestart.IsChecked == true;
        string text = _vm.Describe(_stripNames);
        VmSummary.Text = text.Length == 0 ? "Nothing chosen yet." : "This action: " + text + ".";
        VmSummary.Foreground = (Brush)FindResource(text.Length == 0 ? "Muted" : "Text");
    }

    private async void OnVmCapture(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        try
        {
            string script = await Task.Run(() => Hub.Runner.Voicemeeter.Snapshot());
            _vm.CopyButtonsFrom(VoicemeeterRouting.FromScript(script, _vm.Strips, _vm.Buses));
            foreach (var paint in _repaint) paint();
            RefreshVmSummary();
            VmStatus.Text = "Filled in. Saved like this, the action puts Voicemeeter back exactly this way.";
            VmStatus.Foreground = (Brush)FindResource("Good");
        }
        catch (VoicemeeterException ex)
        {
            VmStatus.Text = ex.Message;
            VmStatus.Foreground = (Brush)FindResource("Bad");
        }
    }

    private void OnVmClear(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.ClearButtons();
        foreach (var paint in _repaint) paint();
        RefreshVmSummary();
    }

    private void OnVmRestartChanged(object sender, RoutedEventArgs e) => RefreshVmSummary();
    private void OnVmOtherChanged(object sender, TextChangedEventArgs e) => RefreshVmSummary();
    private void OnVmOtherToggle(object sender, RoutedEventArgs e) => ShowOther(VmOtherPanel.Visibility != Visibility.Visible);

    private void ShowOther(bool show)
    {
        VmOtherPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        VmOtherToggle.Content = show ? "Hide other settings" : "Other settings by name…";
    }

    // ---- Hue ----

    private async Task LoadHueAsync()
    {
        var items = new List<HueItem>();
        var hue = Hub.Runner.Hue;
        if (!hue.Configured)
        {
            HueStatus.Text = "Hue is not connected yet. Pair with your Hue Bridge on the Settings screen, then come back here.";
        }
        else
        {
            HueStatus.Text = "Asking the bridge for your lights…";
            try
            {
                var found = await hue.ListAsync();
                items.AddRange(found.Select(r => new HueItem(r)));
                HueStatus.Text = found.Count == 0 ? "The bridge is connected but has no lights yet." : "Choose what this action controls.";
            }
            catch (HueException ex)
            {
                HueStatus.Text = ex.Message;
            }
        }
        // Keep whatever was saved selectable even if the bridge cannot be reached right now.
        if (_original.HueId != null && items.All(i => i.Resource.Id != _original.HueId))
            items.Insert(0, new HueItem(new HueResource(_original.HueType ?? "light", _original.HueId, _original.HueName ?? "Saved light", null)));

        HueBox.ItemsSource = items;
        HueBox.SelectedItem = items.FirstOrDefault(i => i.Resource.Id == _original.HueId) ?? (items.Count == 1 ? items[0] : null);
        RefreshHueControls();
    }

    private void RefreshHueControls()
    {
        bool scene = HueBox.SelectedItem is HueItem { Resource.Type: "scene" };
        bool off = HueCommandBox.SelectedIndex == 2;
        HueCommandBox.IsEnabled = !scene;
        HueBrightPanel.Visibility = scene || off ? Visibility.Collapsed : Visibility.Visible;
        HueBrightRow.Visibility = HueBrightBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        HueBrightText.Text = $"{HueBright.Value:F0}%";
    }

    private void OnHueSelected(object sender, SelectionChangedEventArgs e) => RefreshHueControls();
    private void OnHueCommandChanged(object sender, SelectionChangedEventArgs e) { if (IsInitialized && HueBrightPanel != null) RefreshHueControls(); }
    private void OnHueBrightToggled(object sender, RoutedEventArgs e) => RefreshHueControls();
    private void OnHueBrightChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (HueBrightText != null) HueBrightText.Text = $"{e.NewValue:F0}%"; }

    // ---- Keys / Run ----

    private void OnKeyPreset(object sender, RoutedEventArgs e) => KeysBox.Text = (string)((FrameworkElement)sender).Tag;

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose what to open", Filter = "Programs and shortcuts|*.exe;*.lnk;*.bat;*.cmd|All files|*.*" };
        if (dialog.ShowDialog(this) == true) RunPath.Text = dialog.FileName;
    }
}
