using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace KinectController.Core.Actions;

/// <summary>Executes the actions a rule lists: Voicemeeter scripts, Hue commands, key presses, programs, web requests.</summary>
public sealed class ActionRunner : IActionRunner, IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public VoicemeeterClient Voicemeeter { get; }
    public HueClient Hue { get; }

    public ActionRunner(VoicemeeterClient? voicemeeter = null, HueClient? hue = null)
    {
        Voicemeeter = voicemeeter ?? new VoicemeeterClient();
        Hue = hue ?? new HueClient();
    }

    public async Task<string> ExecuteAsync(ActionDef a, CancellationToken ct = default)
    {
        switch (a.Kind)
        {
            case ActionKind.Voicemeeter:
                string done = Voicemeeter.RunScript(a.Script ?? "");
                return string.IsNullOrWhiteSpace(a.Summary) ? done : "Voicemeeter: " + a.Summary;

            case ActionKind.Hue:
                return await Hue.ExecuteAsync(a, ct).ConfigureAwait(false);

            case ActionKind.Keys:
                KeySender.Send(a.Keys ?? "");
                return "Pressed " + a.Keys;

            case ActionKind.Run:
                if (string.IsNullOrWhiteSpace(a.Path)) throw new InvalidOperationException("No program chosen.");
                using (Process.Start(new ProcessStartInfo { FileName = a.Path, Arguments = a.Args ?? "", UseShellExecute = true })) { }
                return "Started " + Path.GetFileName(a.Path);

            case ActionKind.Http:
                return await SendHttp(a, ct).ConfigureAwait(false);

            default:
                throw new InvalidOperationException("Unknown action type.");
        }
    }

    private async Task<string> SendHttp(ActionDef a, CancellationToken ct)
    {
        if (!Uri.TryCreate(a.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("The web address is not valid.");
        using var req = new HttpRequestMessage(new HttpMethod(string.IsNullOrWhiteSpace(a.Method) ? "POST" : a.Method.Trim().ToUpperInvariant()), uri);

        string? contentType = null;
        var headers = new List<(string, string)>();
        foreach (var line in (a.Headers ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) contentType = value;
            else headers.Add((name, value));
        }
        if (!string.IsNullOrEmpty(a.Body))
        {
            string body = a.Body.TrimStart();
            contentType ??= body.StartsWith('{') || body.StartsWith('[') ? "application/json" : "text/plain";
            req.Content = new StringContent(a.Body, Encoding.UTF8);
            req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        }
        foreach (var (name, value) in headers) req.Headers.TryAddWithoutValidation(name, value);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{uri.Host} answered HTTP {(int)resp.StatusCode}.");
        return $"{req.Method} {uri.Host} → {(int)resp.StatusCode}";
    }

    public void Dispose()
    {
        _http.Dispose();
        Voicemeeter.Dispose();
        Hue.Dispose();
    }
}

/// <summary>Sends key presses to Windows, e.g. "MediaPlayPause", "VolumeUp" or "Ctrl+Alt+M".</summary>
public static class KeySender
{
    private static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = 0x11, ["Control"] = 0x11, ["Alt"] = 0x12, ["Shift"] = 0x10, ["Win"] = 0x5B,
        ["Enter"] = 0x0D, ["Esc"] = 0x1B, ["Escape"] = 0x1B, ["Space"] = 0x20, ["Tab"] = 0x09, ["Backspace"] = 0x08,
        ["Delete"] = 0x2E, ["Insert"] = 0x2D, ["Home"] = 0x24, ["End"] = 0x23, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28, ["PrintScreen"] = 0x2C,
        ["MediaPlayPause"] = 0xB3, ["MediaNext"] = 0xB0, ["MediaPrev"] = 0xB1, ["MediaStop"] = 0xB2,
        ["VolumeMute"] = 0xAD, ["VolumeDown"] = 0xAE, ["VolumeUp"] = 0xAF,
    };

    private static readonly HashSet<ushort> Extended = new()
    {
        0x2E, 0x2D, 0x24, 0x23, 0x21, 0x22, 0x25, 0x26, 0x27, 0x28, 0x5B, 0xB3, 0xB0, 0xB1, 0xB2, 0xAD, 0xAE, 0xAF,
    };

    public static IEnumerable<string> KnownNames => Named.Keys;

    /// <summary>Turns "Ctrl+Shift+F5" into virtual-key codes. Throws if a key name is not recognised.</summary>
    public static List<ushort> Parse(string combo)
    {
        var keys = new List<ushort>();
        foreach (var part in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Named.TryGetValue(part, out var vk)) keys.Add(vk);
            else if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) keys.Add(char.ToUpperInvariant(part[0]));
            else if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part[1..], out int n) && n is >= 1 and <= 24) keys.Add((ushort)(0x70 + n - 1));
            else throw new FormatException($"Unknown key “{part}”.");
        }
        if (keys.Count == 0) throw new FormatException("No key given.");
        return keys;
    }

    public static void Send(string combo)
    {
        var keys = Parse(combo);
        var inputs = new INPUT[keys.Count * 2];
        for (int i = 0; i < keys.Count; i++) inputs[i] = Key(keys[i], false);
        for (int i = 0; i < keys.Count; i++) inputs[keys.Count + i] = Key(keys[keys.Count - 1 - i], true);
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            throw new InvalidOperationException("Windows blocked the key press.");
    }

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = 1,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? 2u : 0u) | (Extended.Contains(vk) ? 1u : 0u) } },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
