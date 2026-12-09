using System.Runtime.InteropServices;
using KinectController.Core;

namespace KinectController.Services;

/// <summary>
/// Short synthesised tones for each cue, so the app can be used from across the room. Every tone sits below
/// 1.5 kHz with a soft attack, which keeps the snap detector (listening above 2 kHz for sharp clicks) from
/// mistaking the app's own beeps for a finger snap.
/// </summary>
public sealed class SoundFeedback : IFeedback, IDisposable
{
    private const int Rate = 22050;
    private readonly Dictionary<Cue, GCHandle> _sounds = new();

    public bool Enabled { get; set; } = true;

    public SoundFeedback()
    {
        Add(Cue.Tick, 0.35, (700, 0.07));
        Add(Cue.Go, 0.5, (1050, 0.22));
        Add(Cue.Captured, 0.45, (780, 0.09), (1170, 0.13));
        Add(Cue.Done, 0.45, (660, 0.09), (880, 0.09), (1320, 0.2));
        Add(Cue.Cancel, 0.4, (520, 0.1), (390, 0.16));
        Add(Cue.Lock, 0.16, (1250, 0.05));
        Add(Cue.Fire, 0.4, (880, 0.07), (1320, 0.12));
        Add(Cue.Error, 0.45, (220, 0.12), (196, 0.2));
    }

    public void Play(Cue cue)
    {
        if (!Enabled || !_sounds.TryGetValue(cue, out var handle)) return;
        // SND_ASYNC | SND_MEMORY | SND_NODEFAULT. The buffers stay pinned for the life of the app.
        PlaySound(handle.AddrOfPinnedObject(), IntPtr.Zero, 0x0001 | 0x0004 | 0x0002);
    }

    private void Add(Cue cue, double volume, params (double Hz, double Seconds)[] notes)
    {
        var samples = new List<short>();
        foreach (var (hz, seconds) in notes)
        {
            int n = (int)(seconds * Rate), fade = (int)(0.012 * Rate);
            for (int i = 0; i < n; i++)
            {
                double env = Math.Min(1.0, Math.Min(i, n - 1 - i) / (double)fade);
                env = env * env * (3 - 2 * env);
                samples.Add((short)(Math.Sin(2 * Math.PI * hz * i / Rate) * env * volume * short.MaxValue));
            }
        }

        var wav = new byte[44 + samples.Count * 2];
        using (var w = new BinaryWriter(new MemoryStream(wav)))
        {
            w.Write("RIFF"u8); w.Write(36 + samples.Count * 2); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(samples.Count * 2);
            foreach (var s in samples) w.Write(s);
        }
        _sounds[cue] = GCHandle.Alloc(wav, GCHandleType.Pinned);
    }

    public void Dispose()
    {
        PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
        foreach (var h in _sounds.Values) h.Free();
        _sounds.Clear();
    }

    [DllImport("winmm.dll")]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);
}
