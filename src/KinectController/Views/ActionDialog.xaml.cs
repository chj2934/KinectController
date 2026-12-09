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
                VmScript.Text = action.Script ?? "";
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
                    if (VoicemeeterClient.Parse(VmScript.Text).Count == 0) throw new FormatException("Add at least one setting, or press Capture.");
                    a.Script = VmScript.Text.Trim();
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

    private async void OnVmCapture(object sender, RoutedEventArgs e)
    {
        try
        {
            string script = await Task.Run(() => Hub.Runner.Voicemeeter.Snapshot());
            VmScript.Text = script;
            VmStatus.Text = "Captured. This action will restore exactly this routing.";
            VmStatus.Foreground = (Brush)FindResource("Good");
        }
        catch (VoicemeeterException ex)
        {
            VmStatus.Text = ex.Message;
            VmStatus.Foreground = (Brush)FindResource("Bad");
        }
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
