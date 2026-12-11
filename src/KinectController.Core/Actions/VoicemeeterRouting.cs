using System.Globalization;
using System.Text.RegularExpressions;

namespace KinectController.Core.Actions;

/// <summary>What a Voicemeeter action does to one button: nothing, switch it on, switch it off, or flip it.</summary>
public enum VmSwitch { Leave, On, Off, Flip }

/// <summary>
/// A Voicemeeter action as buttons instead of a script: for each input, which outputs it plays through and whether
/// it is muted; which outputs are muted; and whether to restart the audio engine. It reads and writes the same
/// script the action runs, so actions written by hand still open, and anything the buttons cannot show is kept
/// word for word in <see cref="Other"/>.
/// </summary>
public sealed class VoicemeeterRouting
{
    public const string RestartCommand = "Command.Restart";

    /// <summary>The largest edition's layout (Potato), used when Voicemeeter is not running to ask.</summary>
    public static readonly string[] PotatoBuses = { "A1", "A2", "A3", "A4", "A5", "B1", "B2", "B3" };
    public const int PotatoStrips = 8, PotatoHardwareStrips = 5;

    public int Strips { get; }
    public IReadOnlyList<string> Buses { get; }
    /// <summary>[input, output]: whether the input plays through that output.</summary>
    public VmSwitch[,] Route { get; }
    public VmSwitch[] StripMute { get; }
    public VmSwitch[] BusMute { get; }
    public bool Restart { get; set; }
    /// <summary>Settings the buttons do not cover, in the order they were written.</summary>
    public List<(string Name, string Value)> Other { get; } = new();

    public VoicemeeterRouting(int strips, IReadOnlyList<string> buses)
    {
        Strips = strips;
        Buses = buses.ToArray();
        Route = new VmSwitch[strips, Buses.Count];
        StripMute = new VmSwitch[strips];
        BusMute = new VmSwitch[Buses.Count];
    }

    public bool IsEmpty => !Restart && Other.Count == 0 && Route.Cast<VmSwitch>().All(s => s == VmSwitch.Leave)
                           && StripMute.All(s => s == VmSwitch.Leave) && BusMute.All(s => s == VmSwitch.Leave);

    public static VoicemeeterRouting FromScript(string? script, int strips, IReadOnlyList<string> buses)
    {
        var r = new VoicemeeterRouting(strips, buses);
        foreach (var (name, value) in VoicemeeterClient.Parse(script))
            if (!r.Take(name, value)) r.Other.Add((name, value));
        return r;
    }

    /// <summary>Sets every button from another routing (such as a capture of how Voicemeeter is now).</summary>
    public void CopyButtonsFrom(VoicemeeterRouting other)
    {
        for (int i = 0; i < Strips; i++)
        {
            StripMute[i] = i < other.Strips ? other.StripMute[i] : VmSwitch.Leave;
            for (int b = 0; b < Buses.Count; b++)
            {
                int ob = IndexOf(other.Buses, Buses[b]);
                Route[i, b] = i < other.Strips && ob >= 0 ? other.Route[i, ob] : VmSwitch.Leave;
            }
        }
        for (int b = 0; b < Buses.Count; b++)
        {
            int ob = IndexOf(other.Buses, Buses[b]);
            BusMute[b] = ob >= 0 ? other.BusMute[ob] : VmSwitch.Leave;
        }
    }

    public void ClearButtons()
    {
        Array.Clear(Route);
        Array.Clear(StripMute);
        Array.Clear(BusMute);
    }

    /// <summary>The script to run: a line per input, then output mutes, then anything else, then the restart.</summary>
    public string ToScript()
    {
        var lines = new List<string>();
        for (int i = 0; i < Strips; i++)
        {
            var parts = new List<string>();
            for (int b = 0; b < Buses.Count; b++)
                if (Route[i, b] != VmSwitch.Leave) parts.Add($"Strip[{i}].{Buses[b]}={Value(Route[i, b])}");
            if (StripMute[i] != VmSwitch.Leave) parts.Add($"Strip[{i}].Mute={Value(StripMute[i])}");
            if (parts.Count > 0) lines.Add(string.Join("; ", parts));
        }
        var mutes = Enumerable.Range(0, Buses.Count).Where(b => BusMute[b] != VmSwitch.Leave).Select(b => $"Bus[{b}].Mute={Value(BusMute[b])}").ToList();
        if (mutes.Count > 0) lines.Add(string.Join("; ", mutes));
        if (Other.Count > 0) lines.Add(string.Join("; ", Other.Select(o => $"{o.Name}={o.Value}")));
        if (Restart) lines.Add(RestartCommand + "=1");
        return string.Join("\n", lines);
    }

    /// <summary>In words, e.g. "Virtual inputs 1, 2, 3: A3 on; restart audio engine".</summary>
    /// <param name="stripNames">What each input is called ("Input 1", "Virtual input 1"...).</param>
    public string Describe(IReadOnlyList<string> stripNames)
    {
        var parts = new List<string>();

        // Inputs that do the same thing are named together.
        var groups = new List<(string Change, List<string> Inputs)>();
        for (int i = 0; i < Strips; i++)
        {
            var changes = new List<string>();
            for (int b = 0; b < Buses.Count; b++)
                if (Route[i, b] != VmSwitch.Leave) changes.Add($"{Buses[b]} {Word(Route[i, b])}");
            if (StripMute[i] != VmSwitch.Leave) changes.Add($"mute {Word(StripMute[i])}");
            if (changes.Count == 0) continue;
            string change = string.Join(", ", changes), name = i < stripNames.Count ? stripNames[i] : $"Strip[{i}]";
            int g = groups.FindIndex(x => x.Change == change);
            if (g >= 0) groups[g].Inputs.Add(name);
            else groups.Add((change, new List<string> { name }));
        }
        foreach (var (change, inputs) in groups) parts.Add($"{Wording.List(inputs)}: {change}");

        var mutes = Enumerable.Range(0, Buses.Count).Where(b => BusMute[b] != VmSwitch.Leave).Select(b => $"{Buses[b]} {Word(BusMute[b])}").ToList();
        if (mutes.Count > 0) parts.Add("output mute " + string.Join(", ", mutes));
        if (Other.Count > 0) parts.Add(Other.Count == 1 ? "1 other setting" : $"{Other.Count} other settings");
        if (Restart) parts.Add("restart audio engine");
        return string.Join("; ", parts);
    }

    public static string Word(VmSwitch s) => s switch { VmSwitch.On => "on", VmSwitch.Off => "off", VmSwitch.Flip => "flipped", _ => "left alone" };

    private static string Value(VmSwitch s) => s switch { VmSwitch.On => "1", VmSwitch.Off => "0", _ => "toggle" };

    private static VmSwitch? Switch(string value)
    {
        if (value.Equals("toggle", StringComparison.OrdinalIgnoreCase)) return VmSwitch.Flip;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return null;
        return v == 1 ? VmSwitch.On : v == 0 ? VmSwitch.Off : null;
    }

    private static int IndexOf(IReadOnlyList<string> list, string name)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Puts a setting on a button if there is one for it; false leaves it for <see cref="Other"/>.</summary>
    private bool Take(string name, string value)
    {
        if (name.Equals(RestartCommand, StringComparison.OrdinalIgnoreCase))
        {
            if (Switch(value) != VmSwitch.On) return false;
            Restart = true;
            return true;
        }
        var m = Regex.Match(name, @"^(Strip|Bus)\[(\d{1,2})\]\.(\w+)$", RegexOptions.IgnoreCase);
        if (!m.Success || Switch(value) is not VmSwitch s) return false;
        int i = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        string what = m.Groups[3].Value;
        bool mute = what.Equals("Mute", StringComparison.OrdinalIgnoreCase);
        if (m.Groups[1].Value.Equals("Strip", StringComparison.OrdinalIgnoreCase))
        {
            if (i >= Strips) return false;
            if (mute) StripMute[i] = s;
            else if (IndexOf(Buses, what) is int b and >= 0) Route[i, b] = s;
            else return false;
            return true;
        }
        if (i >= Buses.Count || !mute) return false;
        BusMute[i] = s;
        return true;
    }
}

public static class Wording
{
    /// <summary>
    /// Names in a list, with numbered ones of the same kind put together: "Virtual inputs 1, 2, 3",
    /// "Input 1, Virtual input 2".
    /// </summary>
    public static string List(IReadOnlyList<string> names)
    {
        if (names.Count == 1) return names[0];
        var numbered = names.Select(n => Regex.Match(n, @"^(.*\S) (\d+)$")).ToList();
        bool alike = names.Count > 1 && numbered.All(m => m.Success) && numbered.Select(m => m.Groups[1].Value).Distinct().Count() == 1;
        return alike
            ? numbered[0].Groups[1].Value + "s " + string.Join(", ", numbered.Select(m => m.Groups[2].Value))
            : string.Join(", ", names);
    }
}
