using System.Runtime.InteropServices;

namespace KinectController.Core.Actions;

/// <summary>
/// The master volume of Windows' default playback device: the same level as the volume icon by the clock.
/// Uses the Core Audio API directly. Each instance looks the device up once, so a new hold of the slider follows
/// a change of default device.
/// </summary>
public sealed class WindowsVolume : IVolumeControl, IDisposable
{
    private const int ENotFound = unchecked((int)0x80070490);
    private IAudioEndpointVolume? _endpoint;

    public string Name { get; private set; } = "Windows volume";

    /// <summary>The default device's name and level, or null if Windows has no playback device.</summary>
    public static (string Name, float Level)? Peek()
    {
        try
        {
            using var v = new WindowsVolume();
            float level = v.Read();
            return (v.Name, level);
        }
        catch (Exception e) when (e is InvalidOperationException or COMException)
        {
            return null;
        }
    }

    private IAudioEndpointVolume Endpoint()
    {
        if (_endpoint != null) return _endpoint;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device);
            if (hr == ENotFound) throw new InvalidOperationException("Windows has no sound output set up.");
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                Name = FriendlyName(device) ?? Name;
                var iid = typeof(IAudioEndpointVolume).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var o));
                _endpoint = (IAudioEndpointVolume)o;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
        return _endpoint;
    }

    public float Read()
    {
        Marshal.ThrowExceptionForHR(Endpoint().GetMasterVolumeLevelScalar(out float level));
        return level;
    }

    public void Write(float level)
    {
        var context = Guid.Empty;
        Marshal.ThrowExceptionForHR(Endpoint().SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref context));
    }

    public string Format(float level) => $"{Math.Round(level * 100)}%";

    public void Dispose()
    {
        if (_endpoint != null) Marshal.ReleaseComObject(_endpoint);
        _endpoint = null;
    }

    private static string? FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) != 0) return null;
        try
        {
            var key = new PropertyKey { FormatId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), PropertyId = 14 };
            if (store.GetValue(ref key, out var value) != 0) return null;
            try
            {
                return value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    // ---- Core Audio interop (mmdeviceapi.h, endpointvolume.h) ----

    private const int ClsCtxAll = 0x17;

    private enum DataFlow { Render = 0, Capture = 1 }
    private enum Role { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    /// <summary>PROPVARIANT: 16 bytes in a 32-bit process, 24 in a 64-bit one.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        private ushort _reserved1, _reserved2, _reserved3;
        public IntPtr Pointer;
        private IntPtr _more;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(DataFlow flow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(DataFlow flow, Role role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
