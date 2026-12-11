using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace KinectController.Core.Actions;

/// <summary>The handful of Voicemeeter Remote API calls the app uses; abstracted so the script logic can be tested.</summary>
public interface IVoicemeeterApi
{
    int Login();
    int Logout();
    int GetVoicemeeterType(out int type);
    int IsParametersDirty();
    int GetFloat(string name, out float value);
    int GetString(string name, out string value);
    int SetParameters(string script);
}

public sealed record VmChannel(int Index, string Name, string Label, string Device, bool Physical);

public sealed record VoicemeeterInfo(string Edition, IReadOnlyList<VmChannel> Strips, IReadOnlyList<VmChannel> Buses);

public sealed class VoicemeeterException : Exception
{
    public VoicemeeterException(string message) : base(message) { }
}

/// <summary>Talks to a running Voicemeeter through its official Remote API (in-process, no network).</summary>
public sealed class VoicemeeterClient : IDisposable
{
    /// <summary>The names Windows gives Voicemeeter's virtual inputs, in order.</summary>
    public static readonly string[] VirtualInputDevices = { "Voicemeeter Input", "Voicemeeter AUX Input", "Voicemeeter VAIO3 Input" };

    private readonly IVoicemeeterApi _api;
    private readonly object _lock = new();
    private bool _loggedIn;

    public VoicemeeterClient(IVoicemeeterApi? api = null)
    {
        _api = api ?? new NativeVoicemeeterApi();
    }

    private int Connect()
    {
        if (!_loggedIn)
        {
            int r;
            try { r = _api.Login(); }
            catch (DllNotFoundException) { throw new VoicemeeterException("Voicemeeter is not installed."); }
            if (r < 0 && r != -2) throw new VoicemeeterException($"Could not connect to Voicemeeter (code {r}).");
            _loggedIn = true;
            Thread.Sleep(120); // the API needs a moment after login before parameters are readable
        }
        if (_api.GetVoicemeeterType(out int type) != 0 || type <= 0)
            throw new VoicemeeterException("Voicemeeter is not running.");
        return type > 3 ? type - 3 : type; // 4-6 are the 64-bit builds of 1-3
    }

    private static (string Name, int PhysStrips, int VirtStrips, int PhysBuses, int VirtBuses) Layout(int type) => type switch
    {
        1 => ("Voicemeeter", 2, 1, 1, 1),
        2 => ("Voicemeeter Banana", 3, 2, 3, 2),
        _ => ("Voicemeeter Potato", 5, 3, 5, 3),
    };

    private static List<string> BusNames(int physical, int virt)
    {
        var names = new List<string>();
        for (int i = 1; i <= physical; i++) names.Add("A" + i);
        for (int i = 1; i <= virt; i++) names.Add("B" + i);
        return names;
    }

    public VoicemeeterInfo GetInfo()
    {
        lock (_lock)
        {
            var (edition, ps, vs, pb, vb) = Layout(Connect());
            Refresh();
            var strips = new List<VmChannel>();
            for (int i = 0; i < ps + vs; i++)
            {
                bool phys = i < ps;
                strips.Add(new VmChannel(i, phys ? $"Input {i + 1}" : $"Virtual input {i - ps + 1}",
                    Str($"Strip[{i}].Label"), phys ? Str($"Strip[{i}].device.name") : "", phys));
            }
            var names = BusNames(pb, vb);
            var buses = new List<VmChannel>();
            for (int i = 0; i < pb + vb; i++)
            {
                bool phys = i < pb;
                buses.Add(new VmChannel(i, names[i], Str($"Bus[{i}].Label"), phys ? Str($"Bus[{i}].device.name") : "", phys));
            }
            return new VoicemeeterInfo(edition, strips, buses);
        }
    }

    /// <summary>
    /// Captures the current routing (which inputs feed which outputs, plus mutes) as a script that restores it.
    /// Set Voicemeeter up the way you want it, capture, and the gesture will put it back exactly like that.
    /// </summary>
    public string Snapshot()
    {
        lock (_lock)
        {
            var (_, ps, vs, pb, vb) = Layout(Connect());
            Refresh();
            var names = BusNames(pb, vb);
            var sb = new StringBuilder();
            for (int i = 0; i < ps + vs; i++)
            {
                foreach (var n in names) sb.Append($"Strip[{i}].{n}={Flag($"Strip[{i}].{n}")}; ");
                sb.Append($"Strip[{i}].Mute={Flag($"Strip[{i}].Mute")};\n");
            }
            for (int i = 0; i < pb + vb; i++) sb.Append($"Bus[{i}].Mute={Flag($"Bus[{i}].Mute")}; ");
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>
    /// Runs a Voicemeeter parameter script, e.g. <c>Strip[5].A1=0; Strip[5].A2=1</c>. In addition to the normal
    /// syntax, <c>Name=toggle</c> flips an on/off parameter. Lines starting with # are comments.
    /// </summary>
    public string RunScript(string script)
    {
        var statements = Parse(script);
        if (statements.Count == 0) throw new VoicemeeterException("The Voicemeeter script is empty.");
        lock (_lock)
        {
            Connect();
            var sb = new StringBuilder();
            bool refreshed = false;
            foreach (var (name, value) in statements)
            {
                string v = value;
                if (v.Equals("toggle", StringComparison.OrdinalIgnoreCase))
                {
                    if (!refreshed) { Refresh(); refreshed = true; }
                    if (_api.GetFloat(name, out float cur) != 0) throw new VoicemeeterException($"Voicemeeter has no parameter “{name}”.");
                    v = cur > 0.5f ? "0" : "1";
                }
                sb.Append(name).Append('=').Append(v).Append(';');
            }
            int r = _api.SetParameters(sb.ToString());
            if (r > 0) throw new VoicemeeterException($"Voicemeeter rejected statement {r}: {statements[Math.Min(r, statements.Count) - 1].Name}");
            if (r < 0) throw new VoicemeeterException(r == -2 ? "Voicemeeter is not running." : $"Voicemeeter script failed (code {r}).");
            return statements.Count == 1 ? $"Voicemeeter: {statements[0].Name}={statements[0].Value}" : $"Voicemeeter: {statements.Count} settings applied";
        }
    }

    /// <summary>Reads one parameter as it is right now, e.g. <c>Strip[5].Gain</c>.</summary>
    public float GetParameter(string name)
    {
        lock (_lock)
        {
            Connect();
            Refresh();
            if (_api.GetFloat(name, out float value) != 0) throw new VoicemeeterException($"Voicemeeter has no parameter “{name}”.");
            return value;
        }
    }

    public void SetParameter(string name, float value)
    {
        lock (_lock)
        {
            Connect();
            int r = _api.SetParameters(name + "=" + value.ToString("0.###", CultureInfo.InvariantCulture) + ";");
            if (r > 0) throw new VoicemeeterException($"Voicemeeter has no parameter “{name}”.");
            if (r < 0) throw new VoicemeeterException(r == -2 ? "Voicemeeter is not running." : $"Voicemeeter did not take the change (code {r}).");
        }
    }

    public static List<(string Name, string Value)> Parse(string? script)
    {
        var result = new List<(string, string)>();
        foreach (var rawLine in (script ?? "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//")) continue;
            foreach (var part in line.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) throw new VoicemeeterException($"Not a setting: “{part}” (expected Name=value).");
                result.Add((part[..eq].Trim(), part[(eq + 1)..].Trim()));
            }
        }
        return result;
    }

    /// <summary>
    /// Brings the values the API hands out up to date. Voicemeeter answers "something changed" first and only has
    /// the new values once it answers "nothing new", so it is asked until then. Asking just once left the first
    /// value read after a change stale: a fader that had been turned down still read its old level.
    /// </summary>
    private void Refresh()
    {
        for (int i = 0; i < 20 && _api.IsParametersDirty() > 0; i++) Thread.Sleep(5);
    }

    private string Str(string name) => _api.GetString(name, out var s) == 0 ? s : "";
    private string Flag(string name) => _api.GetFloat(name, out var v) == 0 && v > 0.5f ? "1" : "0";

    public void Dispose()
    {
        lock (_lock)
        {
            if (!_loggedIn) return;
            _loggedIn = false;
            try { _api.Logout(); } catch (DllNotFoundException) { }
        }
    }
}

/// <summary>
/// A Voicemeeter fader (a strip or a bus) as a volume for the hand slider. The slider's 0 to 1 runs from -60 dB
/// (silent) to 0 dB, even steps in decibels, which is how loudness is heard. A fader already above 0 dB reads
/// above 1 and is never pushed any higher.
/// </summary>
public sealed class VoicemeeterVolume : IVolumeControl
{
    public const float SilentDb = -60f;
    private readonly VoicemeeterClient _vm;
    private readonly string _parameter;

    /// <param name="channel">"Strip[5]" or "Bus[0]".</param>
    public VoicemeeterVolume(VoicemeeterClient vm, string channel, string? name = null)
    {
        if (!IsChannel(channel)) throw new ArgumentException($"Not a Voicemeeter strip or bus: “{channel}”.", nameof(channel));
        _vm = vm;
        _parameter = channel + ".Gain";
        Name = "Voicemeeter " + (string.IsNullOrWhiteSpace(name) ? channel : name);
    }

    public string Name { get; }
    public float Read() => ToLevel(_vm.GetParameter(_parameter));
    public void Write(float level) => _vm.SetParameter(_parameter, MathF.Round(ToDb(level), 1));
    public string Format(float level) => $"{ToDb(level):0.0} dB";

    /// <summary>A strip or bus name such as "Strip[5]" or "Bus[0]" (and nothing that could smuggle in other settings).</summary>
    public static bool IsChannel(string? id) => id != null && System.Text.RegularExpressions.Regex.IsMatch(id, @"^(Strip|Bus)\[\d{1,2}\]$");

    public static float ToLevel(float db) => (db - SilentDb) / -SilentDb;
    public static float ToDb(float level) => SilentDb + level * -SilentDb;
}

internal sealed class NativeVoicemeeterApi : IVoicemeeterApi
{
    private const string Dll = "VoicemeeterRemote64.dll";

    static NativeVoicemeeterApi()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeVoicemeeterApi).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Dll) return IntPtr.Zero; // everything else resolves normally
        var dir = InstallDir();
        var path = dir == null ? null : Path.Combine(dir, Dll);
        if (path == null || !File.Exists(path)) throw new DllNotFoundException("Voicemeeter Remote API not found.");
        return NativeLibrary.Load(path);
    }

    private static string? InstallDir()
    {
        const string key = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\VB:Voicemeeter {17359A74-1236-5467}";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("UninstallString") is string uninstall)
            {
                var dir = Path.GetDirectoryName(uninstall.Trim('"'));
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // fall through to the default location
        }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VB", "Voicemeeter");
        return Directory.Exists(fallback) ? fallback : null;
    }

    public int Login() => VBVMR_Login();
    public int Logout() => VBVMR_Logout();
    public int GetVoicemeeterType(out int type) => VBVMR_GetVoicemeeterType(out type);
    public int IsParametersDirty() => VBVMR_IsParametersDirty();
    public int GetFloat(string name, out float value) => VBVMR_GetParameterFloat(name, out value);
    public int SetParameters(string script) => VBVMR_SetParametersW(script);

    public int GetString(string name, out string value)
    {
        IntPtr buffer = Marshal.AllocHGlobal(2 * 513);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            int r = VBVMR_GetParameterStringW(name, buffer);
            value = r == 0 ? Marshal.PtrToStringUni(buffer) ?? "" : "";
            return r;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport(Dll)] private static extern int VBVMR_Login();
    [DllImport(Dll)] private static extern int VBVMR_Logout();
    [DllImport(Dll)] private static extern int VBVMR_GetVoicemeeterType(out int type);
    [DllImport(Dll)] private static extern int VBVMR_IsParametersDirty();
    [DllImport(Dll)] private static extern int VBVMR_GetParameterFloat([MarshalAs(UnmanagedType.LPStr)] string name, out float value);
    [DllImport(Dll)] private static extern int VBVMR_GetParameterStringW([MarshalAs(UnmanagedType.LPStr)] string name, IntPtr buffer);
    [DllImport(Dll)] private static extern int VBVMR_SetParametersW([MarshalAs(UnmanagedType.LPWStr)] string script);
}
