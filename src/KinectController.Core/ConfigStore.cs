using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KinectController.Core;

/// <summary>Loads and saves the configuration (config.json) and each gesture's recorded examples (gestures/&lt;id&gt;.json).</summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly JsonSerializerOptions JsonCompact = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly object _ioLock = new();
    private readonly Dictionary<string, GestureData> _data = new();

    public string Folder { get; }
    public AppConfig Config { get; private set; } = new();

    public ConfigStore(string folder)
    {
        Folder = folder;
    }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KinectController");

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonCompact), JsonCompact)!;

    private string ConfigPath => Path.Combine(Folder, "config.json");
    private string GesturePath(string id) => Path.Combine(Folder, "gestures", id + ".json");

    public void Load()
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(Path.Combine(Folder, "gestures"));
            _data.Clear();
            if (File.Exists(ConfigPath))
            {
                try
                {
                    Config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Json) ?? new AppConfig();
                    Config.Settings.Slider.Upgrade();
                }
                catch (JsonException)
                {
                    // Keep the unreadable file for the user rather than silently overwriting it.
                    File.Copy(ConfigPath, ConfigPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
                    Config = new AppConfig();
                }
            }
            foreach (var g in Config.Gestures)
            {
                var p = GesturePath(g.Id);
                if (!File.Exists(p)) continue;
                try { _data[g.Id] = JsonSerializer.Deserialize<GestureData>(File.ReadAllText(p), JsonCompact) ?? new GestureData(); }
                catch (JsonException) { _data[g.Id] = new GestureData(); }
            }
        }
    }

    public void Save()
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(Folder);
            WriteAtomic(ConfigPath, JsonSerializer.Serialize(Config, Json));
        }
    }

    public GestureData Data(string gestureId)
    {
        lock (_ioLock)
        {
            if (!_data.TryGetValue(gestureId, out var d)) _data[gestureId] = d = new GestureData();
            return d;
        }
    }

    public void SaveData(string gestureId)
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(Path.Combine(Folder, "gestures"));
            WriteAtomic(GesturePath(gestureId), JsonSerializer.Serialize(Data(gestureId), JsonCompact));
        }
    }

    public void DeleteData(string gestureId)
    {
        lock (_ioLock)
        {
            _data.Remove(gestureId);
            var p = GesturePath(gestureId);
            if (File.Exists(p)) File.Delete(p);
        }
    }

    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }
}

/// <summary>Protects small secrets (the Hue application key) with Windows DPAPI for the current user.</summary>
public static class Secret
{
    private const string Prefix = "dpapi:";

    public static string Protect(string plain)
    {
        try
        {
            return Prefix + Convert.ToBase64String(Crypt(Encoding.UTF8.GetBytes(plain), true));
        }
        catch (Win32Exception)
        {
            return plain;
        }
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored;
        try
        {
            return Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(stored[Prefix.Length..]), false));
        }
        catch (Exception e) when (e is Win32Exception or FormatException)
        {
            return null; // protected by a different Windows user or machine: needs pairing again
        }
    }

    private static byte[] Crypt(byte[] input, bool protect)
    {
        var pin = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = pin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            pin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);
}
