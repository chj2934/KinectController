namespace KinectController.Core.Recognition;

public sealed record GestureHit(string GestureId, string Name, float Score, float Threshold, int StartFrame, int EndFrame, double Time);

public readonly record struct GestureMeter(string Id, string Name, float Score, float Threshold);

/// <summary>
/// Watches the live feature stream for every trained gesture at once and reports a hit the moment a match
/// stops improving. A gesture fires only if its best positive example is closer than its threshold and closer
/// than any "not this" example the user has marked.
/// </summary>
public sealed class GestureRecognizer
{
    private sealed class Runtime
    {
        public required GestureModel Model;
        /// <summary>The live pose reduced to what this gesture focuses on: one buffer per projection.</summary>
        public float[][] Focused = Array.Empty<float[]>();
        public TemplateMatcher[] Pos = Array.Empty<TemplateMatcher>();
        public TemplateMatcher[] Neg = Array.Empty<TemplateMatcher>();
        public int[] PosProjection = Array.Empty<int>();
        public int[] NegProjection = Array.Empty<int>();
        public float Score = float.PositiveInfinity;
        public bool Pending;
        public float BestScore;
        public int BestFrame, BestStart, Stale, PendingSince;
        public double BlockedUntil;
        public double HeldSince = -1;
        public bool Latched;
    }

    /// <summary>Longest a match may keep improving before it fires regardless (two thirds of a second).</summary>
    private const int MaxPendingFrames = 20;

    private readonly List<Runtime> _g = new();

    /// <summary>Frames a match must go without improving before it fires. Lower is snappier, higher is steadier.</summary>
    public int SettleFrames { get; set; } = 2;
    /// <summary>Seconds before the same gesture may fire again.</summary>
    public double Refractory { get; set; } = 0.8;
    /// <summary>Seconds other gestures are held back after one fires.</summary>
    public double CrossBlock { get; set; } = 0.4;

    public IEnumerable<GestureModel> Models => _g.Select(r => r.Model);

    public void SetModels(IEnumerable<GestureModel> models)
    {
        _g.Clear();
        foreach (var m in models)
        {
            if (!m.Usable) continue;
            _g.Add(new Runtime
            {
                Model = m,
                Focused = m.Projections.Select(p => new float[p.Width]).ToArray(),
                Pos = m.Positives.Select(t => new TemplateMatcher(t)).ToArray(),
                Neg = m.Negatives.Select(t => new TemplateMatcher(t)).ToArray(),
                PosProjection = m.Positives.Select(t => t.Projection).ToArray(),
                NegProjection = m.Negatives.Select(t => t.Projection).ToArray(),
            });
        }
    }

    /// <summary>Forget all in-progress matches (the tracked person changed or left).</summary>
    public void Reset()
    {
        foreach (var g in _g) ResetRuntime(g);
    }

    private static void ResetRuntime(Runtime g)
    {
        foreach (var m in g.Pos) m.Reset();
        foreach (var m in g.Neg) m.Reset();
        g.Score = float.PositiveInfinity;
        g.Pending = false;
        g.HeldSince = -1;
        g.Latched = false;
    }

    public GestureHit? Push(ReadOnlySpan<float> x, int frame, double time)
    {
        Runtime? poseHit = null;

        foreach (var g in _g)
        {
            if (!g.Model.Def.Enabled)
            {
                g.Score = float.PositiveInfinity;
                g.Pending = false;
                continue;
            }
            float thr = g.Model.Threshold;

            // Look only at the measurements this gesture is made with; the rest of the body is never compared.
            for (int p = 0; p < g.Focused.Length; p++) g.Model.Projections[p].Apply(x, g.Focused[p]);

            if (g.Model.Def.Kind == GestureKind.Pose)
            {
                float d = float.PositiveInfinity;
                foreach (var p in g.Model.Poses) d = MathF.Min(d, GestureTrainer.Euclid(g.Focused[p.Projection], p.Data));
                g.Score = d;
                if (d < thr)
                {
                    if (g.HeldSince < 0) g.HeldSince = time;
                    if (poseHit == null && !g.Latched && time >= g.BlockedUntil && time - g.HeldSince >= g.Model.Def.HoldSeconds)
                    {
                        g.BestScore = d; g.BestFrame = frame;
                        g.BestStart = frame - (int)Math.Round(g.Model.Def.HoldSeconds * 30);
                        poseHit = g;
                    }
                }
                else if (d > thr * 1.25f)
                {
                    g.HeldSince = -1;
                    g.Latched = false;
                }
                continue;
            }

            float pos = float.PositiveInfinity, neg = float.PositiveInfinity;
            int start = 0;
            for (int i = 0; i < g.Pos.Length; i++)
            {
                var m = g.Pos[i];
                m.Push(g.Focused[g.PosProjection[i]], frame);
                if (m.Distance < pos) { pos = m.Distance; start = m.Start; }
            }
            for (int i = 0; i < g.Neg.Length; i++)
            {
                var m = g.Neg[i];
                m.Push(g.Focused[g.NegProjection[i]], frame);
                if (m.Distance < neg) neg = m.Distance;
            }
            g.Score = pos;

            bool candidate = time >= g.BlockedUntil && pos < thr && neg > pos;
            if (candidate)
            {
                if (!g.Pending)
                {
                    g.Pending = true; g.PendingSince = frame; g.BestScore = pos; g.BestFrame = frame; g.BestStart = start; g.Stale = 0;
                }
                else if (pos < g.BestScore)
                {
                    // Only a real improvement keeps the match "still getting better"; hair-splitting gains must not delay firing.
                    bool meaningful = g.BestScore - pos > MathF.Max(0.003f, 0.02f * g.BestScore);
                    g.BestScore = pos; g.BestFrame = frame; g.BestStart = start;
                    g.Stale = meaningful ? 0 : g.Stale + 1;
                }
                else
                {
                    g.Stale++;
                }
                if (frame - g.PendingSince >= MaxPendingFrames) g.Stale = SettleFrames;
            }
            else if (g.Pending)
            {
                g.Stale = SettleFrames; // the match has ended, so it is as good as it will get
            }
        }

        // Of everything currently matching, only the strongest (relative to its own threshold) may fire,
        // and only once it has stopped improving.
        Runtime? best = null;
        float bestRatio = float.PositiveInfinity;
        foreach (var g in _g)
        {
            if (!g.Pending) continue;
            float ratio = g.BestScore / g.Model.Threshold;
            if (ratio < bestRatio) { bestRatio = ratio; best = g; }
        }

        Runtime? fire = best != null && best.Stale >= SettleFrames ? best : best == null ? poseHit : null;
        if (fire == null) return null;

        var hit = new GestureHit(fire.Model.Def.Id, fire.Model.Def.Name, fire.BestScore, fire.Model.Threshold,
            fire.BestStart, fire.BestFrame, time);
        if (fire.Model.Def.Kind == GestureKind.Pose) fire.Latched = true; // once per hold; re-arms when the pose is left

        foreach (var g in _g)
        {
            g.BlockedUntil = Math.Max(g.BlockedUntil, time + (g == fire ? Refractory : CrossBlock));
            if (g.Model.Def.Kind == GestureKind.Motion)
            {
                // Start every motion matcher afresh so holding the end pose cannot re-trigger anything.
                foreach (var m in g.Pos) m.Reset();
                foreach (var m in g.Neg) m.Reset();
                g.Pending = false;
            }
        }
        return hit;
    }

    public void CopyMeters(List<GestureMeter> dst)
    {
        dst.Clear();
        foreach (var g in _g) dst.Add(new GestureMeter(g.Model.Def.Id, g.Model.Def.Name, g.Score, g.Model.Threshold));
    }
}
