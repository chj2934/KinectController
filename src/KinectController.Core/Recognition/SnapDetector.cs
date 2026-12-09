namespace KinectController.Core.Recognition;

public readonly record struct SnapEvent(double Time, float PeakDb, float HfRatio);

/// <summary>
/// Listens for a finger snap (or any similarly sharp click) in 16 kHz audio. A snap is a burst that jumps well
/// above the room's background, carries most of its energy above 2 kHz, and dies away again within a few
/// hundredths of a second, which is what separates it from speech, music and other sustained sounds.
/// </summary>
public sealed class SnapDetector
{
    public const int SampleRate = 16000;
    private const int N = 256, Hop = 128;
    private const int HfLow = 32, HfHigh = 120;   // 2.0 kHz .. 7.5 kHz
    private const int AllLow = 2, AllHigh = 127;  // 125 Hz .. 7.9 kHz
    private const int MaxCandidateHops = 15;      // ~120 ms to prove the sound died away

    private enum State { Idle, Candidate, Holdoff }

    private readonly float[] _buf = new float[N * 4];
    private int _fill;
    private readonly float[] _re = new float[N], _im = new float[N], _window = new float[N];
    private readonly float[] _cos = new float[N / 2], _sin = new float[N / 2];
    private readonly int[] _rev = new int[N];
    private readonly float _norm;

    private State _state = State.Idle;
    private float _floorDb = -70f, _prev1 = -70f, _prev2 = -70f;
    private float _peakDb, _peakRatio;
    private int _hops, _holdoff;
    private double _onsetTime;
    private bool _primed;

    public SnapSettings Settings { get; set; } = new();

    /// <summary>Current high-band level, for the on-screen meter (dB).</summary>
    public float LevelDb { get; private set; } = -90f;
    /// <summary>Tracked background level of the room (dB).</summary>
    public float FloorDb => _floorDb;
    /// <summary>When set, every sharp click is reported regardless of loudness, for calibration.</summary>
    public bool Calibrating { get; set; }

    public SnapDetector()
    {
        double wsum = 0;
        for (int i = 0; i < N; i++)
        {
            _window[i] = 0.5f - 0.5f * MathF.Cos(2f * MathF.PI * i / N);
            wsum += _window[i] * _window[i];
        }
        _norm = (float)(2.0 / (N * wsum));
        for (int i = 0; i < N / 2; i++)
        {
            _cos[i] = MathF.Cos(-2f * MathF.PI * i / N);
            _sin[i] = MathF.Sin(-2f * MathF.PI * i / N);
        }
        int bits = 8;
        for (int i = 0; i < N; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) r |= ((i >> b) & 1) << (bits - 1 - b);
            _rev[i] = r;
        }
    }

    /// <summary>Feed audio. <paramref name="endTime"/> is the clock time of the last sample.</summary>
    public void Process(ReadOnlySpan<float> samples, double endTime, List<SnapEvent> events)
    {
        int offset = 0;
        while (offset < samples.Length)
        {
            int take = Math.Min(samples.Length - offset, _buf.Length - _fill);
            samples.Slice(offset, take).CopyTo(_buf.AsSpan(_fill));
            _fill += take;
            offset += take;

            int pos = 0;
            while (_fill - pos >= N)
            {
                int after = (_fill - pos - N) + (samples.Length - offset);
                Analyse(_buf.AsSpan(pos, N), endTime - (after + N / 2) / (double)SampleRate, events);
                pos += Hop;
            }
            if (pos > 0)
            {
                Array.Copy(_buf, pos, _buf, 0, _fill - pos);
                _fill -= pos;
            }
        }
    }

    private void Analyse(ReadOnlySpan<float> frame, double centreTime, List<SnapEvent> events)
    {
        for (int i = 0; i < N; i++)
        {
            _re[_rev[i]] = frame[i] * _window[i];
            _im[i] = 0f;
        }
        Fft();

        float hf = 0f, all = 0f;
        for (int k = AllLow; k <= AllHigh; k++)
        {
            float p = _re[k] * _re[k] + _im[k] * _im[k];
            all += p;
            if (k >= HfLow && k <= HfHigh) hf += p;
        }
        float hfDb = 10f * MathF.Log10(hf * _norm + 1e-12f);
        float ratio = hf / (all + 1e-20f);
        LevelDb = hfDb;

        if (!_primed)
        {
            _primed = true;
            _floorDb = _prev1 = _prev2 = hfDb;
            return;
        }

        var s = Settings;
        switch (_state)
        {
            case State.Idle:
                bool loud = Calibrating ? hfDb - _floorDb >= 10 : hfDb - _floorDb >= s.OnsetDb && hfDb >= s.MinLevelDb;
                if (loud && hfDb - _prev2 >= 8f && ratio >= s.MinHfRatio)
                {
                    _state = State.Candidate;
                    _peakDb = hfDb; _peakRatio = ratio; _hops = 0; _onsetTime = centreTime;
                }
                else
                {
                    // Follow the background down quickly and up slowly, so a noisy room raises the bar.
                    _floorDb += (hfDb - _floorDb) * (hfDb > _floorDb ? 0.03f : 0.3f);
                }
                break;

            case State.Candidate:
                _hops++;
                if (hfDb > _peakDb)
                {
                    if (_hops > 3) { Hold(12); break; } // still building after 24 ms: not a click
                    _peakDb = hfDb;
                    _peakRatio = MathF.Max(_peakRatio, ratio);
                }
                if (hfDb <= _peakDb - (float)s.DecayDb)
                {
                    events.Add(new SnapEvent(_onsetTime, _peakDb, _peakRatio));
                    Hold(20);
                }
                else if (_hops > MaxCandidateHops)
                {
                    Hold(12); // it rang on: speech, music, or some other sustained sound
                }
                break;

            case State.Holdoff:
                _floorDb += (hfDb - _floorDb) * 0.01f;
                if (--_holdoff <= 0 && hfDb - _floorDb < Math.Max(6.0, s.OnsetDb - 3)) _state = State.Idle;
                break;
        }
        _prev2 = _prev1;
        _prev1 = hfDb;
    }

    private void Hold(int hops)
    {
        _state = State.Holdoff;
        _holdoff = hops;
    }

    /// <summary>In-place radix-2 FFT. Input must already be in bit-reversed order.</summary>
    private void Fft()
    {
        for (int size = 2; size <= N; size <<= 1)
        {
            int half = size >> 1, step = N / size;
            for (int start = 0; start < N; start += size)
            {
                for (int k = 0; k < half; k++)
                {
                    float wr = _cos[k * step], wi = _sin[k * step];
                    int a = start + k, b = a + half;
                    float tr = _re[b] * wr - _im[b] * wi;
                    float ti = _re[b] * wi + _im[b] * wr;
                    _re[b] = _re[a] - tr; _im[b] = _im[a] - ti;
                    _re[a] += tr; _im[a] += ti;
                }
            }
        }
    }

    /// <summary>Picks a loudness threshold from a handful of the user's own snaps: 12 dB under their typical peak.</summary>
    public static double CalibratedMinLevel(IReadOnlyList<SnapEvent> snaps)
    {
        var peaks = snaps.Select(e => (double)e.PeakDb).OrderBy(v => v).ToList();
        return Math.Round(peaks[peaks.Count / 2] - 12, 1);
    }
}
