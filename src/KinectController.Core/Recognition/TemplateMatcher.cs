namespace KinectController.Core.Recognition;

/// <summary>
/// A recorded gesture, already projected onto the measurements its gesture focuses on: a flat array of
/// <see cref="Frames"/> rows, each <see cref="Width"/> numbers wide.
/// </summary>
public sealed class Template
{
    public required float[] Data { get; init; }
    public required int Frames { get; init; }
    public required int Width { get; init; }
    /// <summary>Which of the gesture's projections the live pose must go through before being compared with this.</summary>
    public int Projection { get; init; }
}

/// <summary>
/// Streaming subsequence dynamic time warping (the SPRING algorithm). Fed one live frame at a time, it keeps
/// the cheapest alignment of the whole template against any stretch of the stream that ends at the current
/// frame, so a gesture is found wherever it starts and whether it is performed faster or slower than recorded.
/// Cost per frame is O(template length) with no allocation.
/// </summary>
public sealed class TemplateMatcher
{
    /// <summary>Allowed speed range: a match may take between half and twice as long as the recording.</summary>
    public const float MinStretch = 0.5f, MaxStretch = 2.0f;

    private readonly float[] _t;
    private readonly int _m, _width;
    private float[] _d, _dn;
    private int[] _s, _sn;

    /// <summary>
    /// Cost of the best alignment ending at the latest frame, per template frame; infinity if there is none.
    /// Dividing by the template length (not the path length) matters: it means lingering in the final pose adds
    /// cost instead of diluting it, so the score bottoms out at the moment the gesture is completed.
    /// </summary>
    public float Distance { get; private set; } = float.PositiveInfinity;
    /// <summary>Stream frame index at which that alignment starts.</summary>
    public int Start { get; private set; }
    public int Length => _m;

    public TemplateMatcher(Template t)
    {
        _t = t.Data; _m = t.Frames; _width = t.Width;
        _d = new float[_m]; _dn = new float[_m];
        _s = new int[_m]; _sn = new int[_m];
        Reset();
    }

    public void Reset()
    {
        Array.Fill(_d, float.PositiveInfinity);
        Distance = float.PositiveInfinity;
    }

    /// <summary>Feed the next live frame, already projected to this template's width.</summary>
    public void Push(ReadOnlySpan<float> x, int frame)
    {
        var xs = x.Slice(0, _width);
        float[] d = _d, dn = _dn;
        int[] s = _s, sn = _sn;

        // A fresh alignment may begin at this frame for free, which is what lets the gesture start anywhere.
        float diagD = 0f, leftD = 0f;
        int diagS = frame, leftS = frame;

        for (int i = 0; i < _m; i++)
        {
            var ts = new ReadOnlySpan<float>(_t, i * _width, _width);
            float sum = 0f;
            for (int k = 0; k < xs.Length; k++)
            {
                float diff = xs[k] - ts[k];
                sum += diff * diff;
            }
            float cost = MathF.Sqrt(sum);

            float best = diagD; int bs = diagS;                // advance both
            float up = d[i];
            if (up < best) { best = up; bs = s[i]; }            // stream advanced, template held
            if (leftD < best) { best = leftD; bs = leftS; }     // template advanced, stream held

            diagD = up; diagS = s[i];
            float v = cost + best;
            dn[i] = v; sn[i] = bs;
            leftD = v; leftS = bs;
        }

        _d = dn; _dn = d; _s = sn; _sn = s;

        int last = _m - 1;
        float total = dn[last];
        int span = frame - sn[last] + 1;
        Start = sn[last];
        Distance = float.IsInfinity(total) || span < _m * MinStretch || span > _m * MaxStretch
            ? float.PositiveInfinity
            : total / _m;
    }
}
