namespace KinectController.Core.Recognition;

/// <summary>What the trainer made of one demonstration.</summary>
/// <param name="Used">False when it does not match the other demonstrations and was left out.</param>
/// <param name="Nearest">Distance to the most similar other demonstration (lower is more alike).</param>
/// <param name="OtherSide">True when it was performed as the mirror image of the majority (with the other hand).</param>
public sealed record TakeInfo(bool Used, float Nearest, bool OtherSide = false);

/// <summary>Everything the recogniser needs for one gesture, learned from its recorded demonstrations.</summary>
public sealed class GestureModel
{
    public required GestureDef Def { get; init; }
    /// <summary>Match threshold learned from how much the demonstrations differ from each other.</summary>
    public float BaseThreshold { get; set; } = 0.28f;
    /// <summary>How a live pose is reduced to what this gesture cares about. A second entry reads the pose mirrored.</summary>
    public List<Projection> Projections { get; } = new();
    public List<Template> Positives { get; } = new();
    public List<Template> Negatives { get; } = new();
    /// <summary>Pose gestures: single-frame templates (the averaged pose).</summary>
    public List<Template> Poses { get; } = new();

    /// <summary>The body parts this gesture is made with. Nothing else is compared.</summary>
    public List<BodyPart> Focus { get; } = new();
    /// <summary>True when the hand being open or closed is part of the gesture.</summary>
    public bool UsesGrip { get; set; }
    /// <summary>Weight per <see cref="FeatureExtractor.Slots"/> entry; 0 means ignored.</summary>
    public float[] SlotWeights { get; set; } = new float[FeatureExtractor.Slots.Length];
    public Dictionary<GestureExample, TakeInfo> Takes { get; } = new();
    /// <summary>True when the demonstrations disagree with each other so much that recognition will be unreliable.</summary>
    public bool Inconsistent { get; set; }
    /// <summary>True when the gesture is accepted from either side of the body (asked for, or demonstrated both ways).</summary>
    public bool EitherSide { get; set; }
    /// <summary>True when the demonstrations themselves were done on both sides.</summary>
    public bool ShownBothSides { get; set; }
    public int ExampleCount { get; init; }
    public int UsedCount { get; set; }
    public int NegativeCount { get; init; }

    public float Threshold => BaseThreshold * (float)Math.Clamp(Def.Sensitivity, 0.3, 3.0);
    public bool Usable => Def.Kind == GestureKind.Motion ? Positives.Count > 0 : Poses.Count > 0;

    /// <summary>Plain-language description of what the gesture watches, e.g. "your left arm".</summary>
    public string FocusText
    {
        get
        {
            var names = new List<string>();
            void Pair(BodyPart right, BodyPart left, string both, string one)
            {
                bool r = Focus.Contains(right), l = Focus.Contains(left);
                if (r && l) names.Add("both " + both);
                else if (r || l) names.Add(EitherSide ? $"one {one} (either side)" : $"your {(r ? "right" : "left")} {one}");
            }
            Pair(BodyPart.RightArm, BodyPart.LeftArm, "arms", "arm");
            Pair(BodyPart.RightLeg, BodyPart.LeftLeg, "legs", "leg");
            if (Focus.Contains(BodyPart.Head)) names.Add("your head");
            if (Focus.Contains(BodyPart.Torso)) names.Add("how you lean");
            if (names.Count == 0) return "nothing yet";
            string text = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
            return UsesGrip ? text + ", plus whether the hand is open or closed" : text;
        }
    }
}

/// <summary>
/// Learns a gesture from a handful of demonstrations. Besides storing them as templates it works out:
/// which body parts actually carry the gesture (so the rest of the body is ignored), which demonstrations
/// are the odd ones out (so one bad take cannot loosen everything), how much each joint can be trusted
/// (joints you move the same way every time count for more), and how strict the match should be.
/// </summary>
public static class GestureTrainer
{
    public const int MinFrames = 8;
    public const int MaxFrames = 240;
    private const int Dim = FeatureExtractor.Dim;

    /// <summary>A limb counts as taking part if it moves at least this much (metres, RMS) ...</summary>
    private const float MinSpread = 0.03f;
    /// <summary>... and at least this fraction of what the busiest limb moves.</summary>
    private const float RelativeSpread = 0.35f;
    /// <summary>A limb is part of the gesture only if its shared movement is at least this many times its take-to-take differences.</summary>
    private const float MinRepeatability = 3f;
    /// <summary>Above this distance two takes are not the same movement.</summary>
    private const float DifferentMovement = 0.35f;

    private static FeatureSlot[] Slots => FeatureExtractor.Slots;

    /// <summary>Runs a recorded example through the same feature extraction used live.</summary>
    public static float[] Featurize(GestureExample e)
    {
        int n = Math.Min(e.FrameCount, MaxFrames);
        var data = new float[n * Dim];
        var fx = new FeatureExtractor();
        for (int i = 0; i < n; i++) fx.Extract(e.Frame(i), data.AsSpan(i * Dim, Dim));
        return data;
    }

    /// <param name="handShapes">False when the sensor in use cannot tell an open hand from a closed one (a Kinect v1):
    /// hand shape is then left out even if the recordings had it, since it would never match live.</param>
    public static GestureModel Build(GestureDef def, GestureData data, bool handShapes = true)
    {
        var all = data.Examples.Where(e => !e.Negative).ToList();
        var pos = all.Where(e => e.FrameCount >= MinFrames).ToList();
        var neg = data.Examples.Where(e => e.Negative && e.FrameCount >= MinFrames).ToList();
        var model = new GestureModel { Def = def, ExampleCount = all.Count, NegativeCount = neg.Count };
        foreach (var e in all) model.Takes[e] = new TakeInfo(false, float.PositiveInfinity);
        if (pos.Count == 0) return model;

        var raw = pos.Select(Featurize).ToList();
        var flipped = Canonicalise(raw, pos, def.Kind == GestureKind.Pose);
        model.ShownBothSides = flipped.Any(f => f);
        model.EitherSide = def.Mirror || model.ShownBothSides;

        // "Both arms" was often chosen to mean "either hand". If the takes themselves were done on both sides,
        // that is clearly what was meant, so work the focus out from the takes instead.
        var hands = def.Hands == HandsMode.Both && model.ShownBothSides ? HandsMode.Auto : def.Hands;

        if (def.Kind == GestureKind.Pose) BuildPose(model, pos, raw, flipped, hands, handShapes);
        else BuildMotion(model, pos, raw, flipped, neg, hands, handShapes);
        return model;
    }

    /// <summary>
    /// People often demonstrate a one-handed gesture with each hand in turn. Takes that are the mirror image of
    /// the majority are flipped so that they all agree, and the gesture is then accepted from either side.
    /// </summary>
    private static bool[] Canonicalise(List<float[]> raw, List<GestureExample> pos, bool pose)
    {
        int n = raw.Count;
        var flipped = new bool[n];
        if (n < 2) return flipped;

        // Compare on both arms (and both legs, if the sensor could see them): a measure that treats left and right alike.
        var parts = new List<BodyPart> { BodyPart.RightArm, BodyPart.LeftArm };
        if (Reliable(pos, BodyPart.RightLeg) && Reliable(pos, BodyPart.LeftLeg)) { parts.Add(BodyPart.RightLeg); parts.Add(BodyPart.LeftLeg); }
        var proj = Projection.From(PositionWeights(parts));
        var mirrored = raw.Select(MirrorPoses).ToList();

        var same = new float[n, n];  // take i against take j as recorded
        var cross = new float[n, n]; // take i mirrored against take j as recorded
        if (pose)
        {
            var a = raw.Select(r => MeanRow(proj.ApplyAll(r), proj.Width)).ToList();
            var b = mirrored.Select(r => MeanRow(proj.ApplyAll(r), proj.Width)).ToList();
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++) { same[i, j] = Euclid(a[i], a[j]); cross[i, j] = Euclid(b[i], a[j]); }
        }
        else
        {
            var a = raw.Select(proj.ApplyAll).ToList();
            var b = mirrored.Select(proj.ApplyAll).ToList();
            var templates = a.Select(d => MakeTemplate(d, proj.Width, 0)).ToList();
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    same[i, j] = StreamDistance(a[i], templates[j]);
                    cross[i, j] = StreamDistance(b[i], templates[j]);
                }
        }

        static float Cap(float d) => float.IsInfinity(d) ? 1f : MathF.Min(d, 1f);
        for (int pass = 0; pass < 3; pass++)
        {
            bool changed = false;
            for (int i = 0; i < n; i++)
            {
                float keep = 0, flip = 0;
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    bool sameSide = flipped[i] == flipped[j];
                    keep += Cap(sameSide ? same[i, j] : cross[i, j]);
                    flip += Cap(sameSide ? cross[i, j] : same[i, j]);
                }
                if (flip < 0.7f * keep) { flipped[i] = !flipped[i]; changed = true; } // only when the mirror image clearly fits better
            }
            if (!changed) break;
        }
        if (flipped.Count(f => f) * 2 > n)
            for (int i = 0; i < n; i++) flipped[i] = !flipped[i]; // keep the majority as it was performed
        for (int i = 0; i < n; i++)
            if (flipped[i]) raw[i] = mirrored[i];
        return flipped;
    }

    /// <summary>The same recording as seen in a mirror: left and right limbs swapped, sideways movement reversed.</summary>
    private static float[] MirrorPoses(float[] poses)
    {
        var result = new float[poses.Length];
        for (int t = 0; t < poses.Length; t += Dim)
        {
            foreach (var slot in Slots)
            {
                var from = Slots[slot.Mirror];
                for (int i = 0; i < slot.Count; i++)
                    result[t + slot.Offset + i] = poses[t + from.Offset + i] * (slot.Count == 3 && i == 0 ? -1f : 1f);
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ movements

    private sealed class Analysis
    {
        public List<float[]> Trimmed = new();   // full pose vectors, each take cut down to the movement itself
        public float[,] Distance = new float[0, 0]; // [i, j]: take i performed against take j as the template
        public float[] Nearest = Array.Empty<float>();
        public bool[] Outlier = Array.Empty<bool>();
        public bool Inconsistent;
        public List<int> Kept = new();
        public float[]? Signal, Noise;          // per slot; null when fewer than three takes agree
    }

    private static void BuildMotion(GestureModel model, List<GestureExample> pos, List<float[]> raw, bool[] flipped, List<GestureExample> neg, HandsMode hands, bool handShapes)
    {
        var def = model.Def;
        bool mirror = model.EitherSide;

        // 1. Which body parts carry the gesture?
        var parts = ChooseParts(hands, pos, raw);
        if (hands == HandsMode.Auto && parts.Count > 1)
        {
            // A limb that moves in the demonstrations but never the same way twice (fidgeting, adjusting
            // glasses) is not part of the gesture, however much it moved. Each limb is judged on its own:
            // lined up across the takes by itself, is its movement mostly shared, or mostly different?
            var repeatability = new Dictionary<BodyPart, float>();
            foreach (var p in parts)
            {
                var solo = Analyse(raw, PositionWeights(new List<BodyPart> { p }));
                if (solo.Signal == null) { repeatability.Clear(); break; } // too few takes to judge
                int s = LeadSlot(p);
                repeatability[p] = solo.Signal[s] / MathF.Max(solo.Noise![s], 1e-6f);
            }
            // Measured values: a limb doing the gesture scores in the tens to hundreds (its shared movement dwarfs the
            // differences between takes); a limb doing something different each time scores about 1.
            if (repeatability.Count > 0 && repeatability.Values.Max() >= MinRepeatability)
            {
                var steady = parts.Where(p => repeatability[p] >= MinRepeatability).ToList();
                if (steady.Count > 0) parts = steady;
            }
        }
        var a = Analyse(raw, PositionWeights(parts));

        // 2. How much to trust each joint: the ones you move the same way every time count for more.
        var weights = PositionWeights(parts);
        if (a.Noise != null)
        {
            const float floor = 0.05f * 0.05f; // 2.5 cm: below this, differences are sensor noise, not you
            var active = Enumerable.Range(0, Slots.Length).Where(s => weights[s] > 0).ToList();
            foreach (int s in active)
            {
                float prior = Prior(Slots[s]);
                weights[s] = 1f / (a.Noise[s] / (prior * prior) + floor);
            }
            for (int pass = 0; pass < 2; pass++) // normalise, limit how lopsided it can get, normalise again
            {
                // Kept modest (at most about 2:1): a handful of takes is thin evidence for how you vary day to day.
                float mean = active.Average(s => weights[s]);
                foreach (int s in active) weights[s] = pass == 0 ? Math.Clamp(weights[s] / mean, 0.67f, 1.5f) : weights[s] / mean;
            }

            // 3. Hand open/closed: only if the sensor could actually see it, and it changed the same way each time.
            var arms = handShapes ? parts.Where(p => p is BodyPart.RightArm or BodyPart.LeftArm) : Enumerable.Empty<BodyPart>();
            foreach (var arm in arms)
            {
                int g = Array.FindIndex(Slots, s => s.Part == arm && s.Grip);
                float known = a.Kept.Min(i => GripKnownShare(pos[i], arm));
                if (known >= 0.6f && a.Signal![g] >= 0.004f && a.Signal[g] / MathF.Max(a.Noise[g], 1e-6f) >= 2f)
                {
                    weights[g] = 1f;
                    model.UsesGrip = true;
                }
            }
        }

        // 4. Templates and threshold, using the final weighting.
        var proj = Projection.From(weights);
        model.Projections.Add(proj);
        if (mirror) model.Projections.Add(Projection.From(weights, mirrored: true));
        model.SlotWeights = weights;
        model.Focus.AddRange(parts);
        model.Inconsistent = a.Inconsistent;

        var templates = a.Trimmed.Select(t => MakeTemplate(proj.ApplyAll(t), proj.Width, 0)).ToList();
        var nearest = new float[pos.Count];
        void MeasureAgreement()
        {
            for (int i = 0; i < pos.Count; i++)
            {
                nearest[i] = float.PositiveInfinity;
                foreach (int j in a.Kept)
                    if (j != i) nearest[i] = MathF.Min(nearest[i], StreamDistance(templates[i].Data, templates[j]));
            }
        }
        MeasureAgreement();
        if (a.Kept.Count >= 3)
        {
            // A second look with the final weighting: a take that still has no close sibling is set aside too.
            float median = a.Kept.Select(i => nearest[i]).OrderBy(v => v).ElementAt(a.Kept.Count / 2);
            float cutoff = MathF.Max(2.5f * median, DifferentMovement);
            var odd = a.Kept.Where(i => nearest[i] > cutoff).ToList();
            if (odd.Count > 0 && a.Kept.Count - odd.Count >= 2)
            {
                foreach (int i in odd) a.Outlier[i] = true;
                a.Kept = a.Kept.Except(odd).ToList();
                MeasureAgreement();
            }
        }
        model.UsedCount = a.Kept.Count;

        var agreement = new List<float>();
        for (int i = 0; i < pos.Count; i++)
        {
            model.Takes[pos[i]] = new TakeInfo(!a.Outlier[i], nearest[i], flipped[i]);
            if (!a.Outlier[i] && !float.IsInfinity(nearest[i])) agreement.Add(nearest[i]);
        }

        float threshold = 0.28f;
        if (agreement.Count >= 1)
        {
            float mean = agreement.Average();
            float std = MathF.Sqrt(agreement.Sum(v => (v - mean) * (v - mean)) / agreement.Count);
            // A handful of demonstrations under-represents how much a person really varies, so the fewer
            // there are, the more headroom the threshold gets.
            float headroom = agreement.Count switch { <= 2 => 2.0f, 3 => 1.7f, 4 => 1.55f, 5 => 1.45f, _ => 1.4f };
            threshold = MathF.Max(headroom * mean, mean + 3f * std);
        }
        model.BaseThreshold = Math.Clamp(threshold, 0.18f, 0.6f);

        foreach (int i in a.Kept)
        {
            model.Positives.Add(templates[i]);
            if (mirror) model.Positives.Add(MakeTemplate(templates[i].Data, proj.Width, 1));
        }
        foreach (var n in neg)
        {
            var data = proj.ApplyAll(Featurize(n));
            model.Negatives.Add(MakeTemplate(data, proj.Width, 0));
            if (mirror) model.Negatives.Add(MakeTemplate(data, proj.Width, 1));
        }
    }

    /// <summary>
    /// Cuts each take down to the movement of the chosen parts, measures how alike the takes are, sets aside
    /// the odd ones out, and (given three or more that agree) measures per joint how repeatable the movement is.
    /// </summary>
    private static Analysis Analyse(List<float[]> raw, float[] slotWeights)
    {
        var a = new Analysis();
        int n = raw.Count;
        var proj = Projection.From(slotWeights);
        var leads = Enumerable.Range(0, Slots.Length).Where(s => slotWeights[s] > 0 && Slots[s].Lead).Select(s => Slots[s].Offset).ToArray();

        a.Trimmed = raw.Select(r => TrimToMotion(r, leads)).ToList();
        var projected = a.Trimmed.Select(proj.ApplyAll).ToList();
        var templates = projected.Select(p => MakeTemplate(p, proj.Width, 0)).ToList();

        a.Distance = new float[n, n];
        a.Nearest = new float[n];
        a.Outlier = new bool[n];
        for (int i = 0; i < n; i++)
        {
            a.Nearest[i] = float.PositiveInfinity;
            for (int j = 0; j < n; j++)
            {
                if (i == j) continue;
                a.Distance[i, j] = StreamDistance(projected[i], templates[j]);
                a.Nearest[i] = MathF.Min(a.Nearest[i], a.Distance[i, j]);
            }
        }

        if (n >= 2)
        {
            float median = a.Nearest.OrderBy(v => v).ElementAt(n / 2);
            a.Inconsistent = median > DifferentMovement; // the typical take has no sibling that resembles it
            if (n >= 3)
            {
                float cutoff = MathF.Max(2.5f * median, DifferentMovement);
                for (int i = 0; i < n; i++) a.Outlier[i] = a.Nearest[i] > cutoff;
            }
        }
        a.Kept = Enumerable.Range(0, n).Where(i => !a.Outlier[i]).ToList();
        if (a.Kept.Count < 3) return a;

        // The take most like all the others becomes the timeline the rest are lined up against.
        float Between(int i, int j)
        {
            float d = MathF.Min(a.Distance[i, j], a.Distance[j, i]);
            return float.IsInfinity(d) ? 2f : d;
        }
        int medoid = a.Kept.OrderBy(i => a.Kept.Where(j => j != i).Sum(j => Between(i, j))).First();
        int mn = projected[medoid].Length / proj.Width;

        var sum = new double[mn * Dim];
        var sumSq = new double[mn * Dim];
        var row = new double[Dim];
        foreach (int i in a.Kept)
        {
            int ni = projected[i].Length / proj.Width;
            var map = i == medoid ? null : AlignFrames(projected[i], ni, projected[medoid], mn, proj.Width);
            for (int t = 0; t < mn; t++)
            {
                var (first, last) = map == null ? (t, t) : map[t];
                Array.Clear(row);
                for (int f = first; f <= last; f++)
                    for (int d = 0; d < Dim; d++) row[d] += a.Trimmed[i][f * Dim + d];
                int count = last - first + 1;
                for (int d = 0; d < Dim; d++)
                {
                    double v = row[d] / count;
                    sum[t * Dim + d] += v;
                    sumSq[t * Dim + d] += v * v;
                }
            }
        }

        int k = a.Kept.Count;
        a.Signal = new float[Slots.Length];
        a.Noise = new float[Slots.Length];
        for (int s = 0; s < Slots.Length; s++)
        {
            double noise = 0, signal = 0;
            for (int d = Slots[s].Offset; d < Slots[s].Offset + Slots[s].Count; d++)
            {
                double meanOverTime = 0, meanSqOverTime = 0;
                for (int t = 0; t < mn; t++)
                {
                    double mu = sum[t * Dim + d] / k;
                    noise += Math.Max(0, sumSq[t * Dim + d] / k - mu * mu) / mn; // how much the takes disagree
                    meanOverTime += mu / mn;
                    meanSqOverTime += mu * mu / mn;
                }
                signal += Math.Max(0, meanSqOverTime - meanOverTime * meanOverTime); // how much the shared movement moves
            }
            a.Noise[s] = (float)noise;
            a.Signal[s] = (float)signal;
        }
        return a;
    }

    /// <summary>
    /// Which body parts take part. Asked explicitly, it is whatever the user chose. Otherwise: every limb that
    /// was tracked properly and moved a meaningful amount compared with the busiest one.
    /// </summary>
    private static List<BodyPart> ChooseParts(HandsMode hands, List<GestureExample> pos, List<float[]> raw)
    {
        switch (hands)
        {
            case HandsMode.Right: return new List<BodyPart> { BodyPart.RightArm };
            case HandsMode.Left: return new List<BodyPart> { BodyPart.LeftArm };
            case HandsMode.Both: return new List<BodyPart> { BodyPart.RightArm, BodyPart.LeftArm };
        }

        var spread = new Dictionary<BodyPart, float>();
        foreach (var slot in Slots.Where(s => s.Lead))
        {
            if (!Reliable(pos, slot.Part)) continue;
            var perTake = raw.Select(r => RmsSpread(r, slot.Offset) * FeatureExtractor.UnitMetres).OrderBy(v => v).ToList();
            spread[slot.Part] = perTake[perTake.Count / 2];
        }
        float busiest = spread.Count == 0 ? 0 : spread.Values.Max();
        var parts = spread.Where(p => p.Value >= MathF.Max(MinSpread, RelativeSpread * busiest)).Select(p => p.Key).OrderBy(p => p).ToList();
        return parts.Count > 0 ? parts : new List<BodyPart> { BodyPart.RightArm, BodyPart.LeftArm };
    }

    /// <summary>
    /// Arms are always candidates. Legs, head and torso are only considered when the recordings say the sensor
    /// was really tracking them (with the lower body hidden behind a desk, its joints are guesses).
    /// </summary>
    private static bool Reliable(List<GestureExample> takes, BodyPart part)
    {
        if (part is BodyPart.RightArm or BodyPart.LeftArm) return true;
        var joints = part switch
        {
            BodyPart.Head => new[] { JointId.Head },
            BodyPart.Torso => new[] { JointId.SpineBase, JointId.SpineShoulder },
            BodyPart.RightLeg => new[] { JointId.SpineBase, JointId.KneeRight, JointId.AnkleRight },
            _ => new[] { JointId.SpineBase, JointId.KneeLeft, JointId.AnkleLeft },
        };
        foreach (var j in joints)
        {
            float total = 0;
            foreach (var e in takes)
            {
                if (e.TrackedShare(j) is not float share) return false; // older recording: tracking quality unknown
                total += share;
            }
            if (total / takes.Count < 0.8f) return false;
        }
        return true;
    }

    private static float GripKnownShare(GestureExample e, BodyPart arm)
    {
        int hand = arm == BodyPart.RightArm ? 0 : 1, known = 0;
        foreach (var h in e.Hands) if (FeatureExtractor.GripKnown((HandPose)h[hand])) known++;
        return e.Hands.Count == 0 ? 0 : known / (float)e.Hands.Count;
    }

    private static float[] PositionWeights(List<BodyPart> parts)
    {
        var w = new float[Slots.Length];
        for (int s = 0; s < Slots.Length; s++) w[s] = !Slots[s].Grip && parts.Contains(Slots[s].Part) ? 1f : 0f;
        return w;
    }

    private static int LeadSlot(BodyPart part) => Array.FindIndex(Slots, s => s.Part == part && s.Lead);

    /// <summary>The scale already built into each measurement by the feature extractor.</summary>
    private static float Prior(FeatureSlot s) => s.Grip ? 0.3f : s.Lead ? 1f : 0.5f;

    private static Template MakeTemplate(float[] data, int width, int projection) =>
        new() { Data = data, Frames = data.Length / width, Width = width, Projection = projection };

    /// <summary>
    /// Drops the frames before the chosen parts start moving and after they stop, keeping a short lead-in.
    /// The recorder cuts on "any hand moving"; this re-cuts on "the part that matters moving".
    /// </summary>
    private static float[] TrimToMotion(float[] poses, int[] leadOffsets)
    {
        const int window = 4;
        const float perSecond = FeatureExtractor.UnitMetres * 30f / window; // feature units over the window -> m/s
        int n = poses.Length / Dim, first = -1, last = -1;
        for (int t = window; t < n; t++)
        {
            float speed = 0;
            foreach (int o in leadOffsets)
            {
                float dx = poses[t * Dim + o] - poses[(t - window) * Dim + o];
                float dy = poses[t * Dim + o + 1] - poses[(t - window) * Dim + o + 1];
                float dz = poses[t * Dim + o + 2] - poses[(t - window) * Dim + o + 2];
                speed = MathF.Max(speed, MathF.Sqrt(dx * dx + dy * dy + dz * dz) * perSecond);
            }
            if (speed > 0.3f && first < 0) first = t;
            if (speed > 0.2f) last = t;
        }
        if (first < 0) return poses;
        int start = Math.Max(0, first - window - 3), end = Math.Min(n - 1, last + 3);
        if (end - start + 1 < MinFrames || (start == 0 && end == n - 1)) return poses;
        return poses.AsSpan(start * Dim, (end - start + 1) * Dim).ToArray();
    }

    private static float RmsSpread(float[] poses, int offset)
    {
        int n = poses.Length / Dim;
        double mx = 0, my = 0, mz = 0;
        for (int t = 0; t < n; t++) { mx += poses[t * Dim + offset]; my += poses[t * Dim + offset + 1]; mz += poses[t * Dim + offset + 2]; }
        mx /= n; my /= n; mz /= n;
        double sum = 0;
        for (int t = 0; t < n; t++)
        {
            double dx = poses[t * Dim + offset] - mx, dy = poses[t * Dim + offset + 1] - my, dz = poses[t * Dim + offset + 2] - mz;
            sum += dx * dx + dy * dy + dz * dz;
        }
        return (float)Math.Sqrt(sum / n);
    }

    /// <summary>
    /// Lines take <paramref name="a"/> up against take <paramref name="b"/> (dynamic time warping, both ends
    /// pinned) and returns, for every frame of b, the range of a's frames that correspond to it.
    /// </summary>
    private static (int First, int Last)[] AlignFrames(float[] a, int na, float[] b, int nb, int width)
    {
        int stride = nb + 1;
        var cost = new float[(na + 1) * stride];
        Array.Fill(cost, float.PositiveInfinity);
        cost[0] = 0;
        for (int i = 1; i <= na; i++)
        {
            for (int j = 1; j <= nb; j++)
            {
                float c = Euclid(a.AsSpan((i - 1) * width, width), b.AsSpan((j - 1) * width, width));
                float best = MathF.Min(cost[(i - 1) * stride + j - 1], MathF.Min(cost[(i - 1) * stride + j], cost[i * stride + j - 1]));
                cost[i * stride + j] = c + best;
            }
        }

        var map = new (int First, int Last)[nb];
        for (int j = 0; j < nb; j++) map[j] = (int.MaxValue, -1);
        int x = na, y = nb;
        while (x > 0 && y > 0)
        {
            map[y - 1] = (Math.Min(map[y - 1].First, x - 1), Math.Max(map[y - 1].Last, x - 1));
            float diag = cost[(x - 1) * stride + y - 1], up = cost[(x - 1) * stride + y], left = cost[x * stride + y - 1];
            if (diag <= up && diag <= left) { x--; y--; }
            else if (up <= left) x--;
            else y--;
        }
        return map;
    }

    // ------------------------------------------------------------------ poses

    private static void BuildPose(GestureModel model, List<GestureExample> pos, List<float[]> raw, bool[] flipped, HandsMode hands, bool handShapes)
    {
        var def = model.Def;

        List<BodyPart> parts;
        switch (hands)
        {
            case HandsMode.Right: parts = new List<BodyPart> { BodyPart.RightArm }; break;
            case HandsMode.Left: parts = new List<BodyPart> { BodyPart.LeftArm }; break;
            case HandsMode.Both: parts = new List<BodyPart> { BodyPart.RightArm, BodyPart.LeftArm }; break;
            default:
                // An arm resting at the side (or in the lap) in every take is not part of the pose.
                bool rightDown = raw.All(r => MeanHeight(r, Slots[LeadSlot(BodyPart.RightArm)].Offset) < -0.7f);
                bool leftDown = raw.All(r => MeanHeight(r, Slots[LeadSlot(BodyPart.LeftArm)].Offset) < -0.7f);
                parts = new List<BodyPart>();
                if (!rightDown || leftDown) parts.Add(BodyPart.RightArm);
                if (!leftDown || rightDown) parts.Add(BodyPart.LeftArm);
                break;
        }

        var weights = PositionWeights(parts);
        foreach (var arm in parts)
        {
            // Hand shape counts only if the sensor could see it and it was the same throughout (a held fist, an open palm).
            int g = Array.FindIndex(Slots, s => s.Part == arm && s.Grip);
            if (!handShapes || pos.Min(e => GripKnownShare(e, arm)) < 0.6f) continue;
            double sum = 0, sumSq = 0; int count = 0;
            foreach (var r in raw)
                for (int t = 0; t < r.Length / Dim; t++) { double v = r[t * Dim + Slots[g].Offset]; sum += v; sumSq += v * v; count++; }
            double mean = sum / count;
            if (Math.Sqrt(Math.Max(0, sumSq / count - mean * mean)) > 0.06) continue;
            weights[g] = 1f;
            model.UsesGrip = true;
        }

        var proj = Projection.From(weights);
        int w = proj.Width, n = raw.Count;
        var projected = raw.Select(proj.ApplyAll).ToList();
        var means = projected.Select(p => MeanRow(p, w)).ToList();

        // A take that is a different pose from the rest would drag the average somewhere in between: leave it out.
        var outlier = new bool[n];
        if (n >= 3)
        {
            var centre = new float[w];
            for (int d = 0; d < w; d++) centre[d] = means.Select(m => m[d]).OrderBy(v => v).ElementAt(n / 2);
            var off = means.Select(m => Euclid(m, centre)).ToList();
            float cutoff = MathF.Max(2.5f * off.OrderBy(v => v).ElementAt(n / 2), 0.3f);
            for (int i = 0; i < n; i++) outlier[i] = off[i] > cutoff;
            if (outlier.Count(o => o) * 2 > n) Array.Clear(outlier);
        }

        var pose = new float[w];
        int frames = 0;
        for (int i = 0; i < n; i++)
        {
            if (outlier[i]) continue;
            for (int k = 0; k < projected[i].Length; k++) pose[k % w] += projected[i][k];
            frames += projected[i].Length / w;
        }
        for (int d = 0; d < w; d++) pose[d] /= frames;

        double dSum = 0, dSq = 0;
        for (int i = 0; i < n; i++)
        {
            if (outlier[i]) continue;
            for (int t = 0; t < projected[i].Length / w; t++)
            {
                float d = Euclid(projected[i].AsSpan(t * w, w), pose);
                dSum += d; dSq += d * d;
            }
        }
        double dm = dSum / frames, dstd = Math.Sqrt(Math.Max(0, dSq / frames - dm * dm));

        model.BaseThreshold = (float)Math.Clamp(dm + 3 * dstd, 0.3, 0.6);
        model.SlotWeights = weights;
        model.Focus.AddRange(parts);
        model.UsedCount = outlier.Count(o => !o);
        model.Projections.Add(proj);
        model.Poses.Add(MakeTemplate(pose, w, 0));
        if (model.EitherSide)
        {
            model.Projections.Add(Projection.From(weights, mirrored: true));
            model.Poses.Add(MakeTemplate(pose, w, 1));
        }
        for (int i = 0; i < n; i++) model.Takes[pos[i]] = new TakeInfo(!outlier[i], Euclid(means[i], pose), flipped[i]);
    }

    private static float[] MeanRow(float[] data, int width)
    {
        var mean = new float[width];
        int n = data.Length / width;
        for (int k = 0; k < data.Length; k++) mean[k % width] += data[k];
        for (int d = 0; d < width; d++) mean[d] /= n;
        return mean;
    }

    private static float MeanHeight(float[] poses, int offset)
    {
        float sum = 0; int n = 0;
        for (int i = 0; i < poses.Length; i += Dim) { sum += poses[i + offset + 1]; n++; }
        return n == 0 ? 0 : sum / n;
    }

    // ------------------------------------------------------------------ shared

    /// <summary>Distance the live recogniser would report if <paramref name="stream"/> were performed in front of it.</summary>
    public static float StreamDistance(float[] stream, Template template)
    {
        var matcher = new TemplateMatcher(template);
        int w = template.Width, n = stream.Length / w;
        float best = float.PositiveInfinity;
        for (int t = 0; t < n; t++)
        {
            matcher.Push(stream.AsSpan(t * w, w), t);
            if (t >= n - 4) best = MathF.Min(best, matcher.Distance);
        }
        return best;
    }

    public static float Euclid(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float sum = 0;
        for (int k = 0; k < a.Length; k++)
        {
            float d = a[k] - b[k];
            sum += d * d;
        }
        return MathF.Sqrt(sum);
    }
}
