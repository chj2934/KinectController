using System.Numerics;

namespace KinectController.Core.Recognition;

/// <summary>A target with its position in the room worked out from the pointing samples.</summary>
public sealed class TargetRuntime
{
    public required TargetDef Def { get; init; }
    public Vector3 Position { get; init; }
    /// <summary>False when the target has no samples yet and so cannot be pointed at.</summary>
    public bool Placed { get; init; }
    /// <summary>True when two or more samples from different spots agreed on a position.</summary>
    public bool Triangulated { get; init; }
    /// <summary>How closely the sample rays converge (metres); smaller is better.</summary>
    public float SpreadMetres { get; init; }

    /// <summary>Index of a sample that disagrees with the rest and was left out, or -1.</summary>
    public int OutlierIndex { get; init; } = -1;
    /// <summary>True when there are several samples whose lines never meet (they were aimed at different things).</summary>
    public bool Diverging { get; init; }

    /// <summary>Above this spread (metres) the pointing lines are not really agreeing on a position.</summary>
    public const float LooseSpread = 0.35f;

    public static TargetRuntime Solve(TargetDef def, RayModel model)
    {
        var rays = def.Samples.Select(s => s.ToRay(model)).ToList();
        if (rays.Count == 0) return new TargetRuntime { Def = def };

        bool diverging = false;
        if (rays.Count >= 2)
        {
            bool all = Geo.IntersectRays(rays, out var p, out var rms);
            if (all && rms <= LooseSpread)
                return new TargetRuntime { Def = def, Position = p, Placed = true, Triangulated = true, SpreadMetres = rms };

            // One wobbly or mis-aimed sample should not spoil the rest: see if leaving a single one out makes them agree.
            if (rays.Count >= 3)
            {
                int odd = -1;
                Vector3 best = default;
                float bestRms = float.MaxValue;
                for (int i = 0; i < rays.Count; i++)
                {
                    var rest = rays.Where((_, k) => k != i).ToList();
                    if (Geo.IntersectRays(rest, out var q, out var r) && r < bestRms) { odd = i; best = q; bestRms = r; }
                }
                if (odd >= 0 && bestRms <= LooseSpread)
                    return new TargetRuntime { Def = def, Position = best, Placed = true, Triangulated = true, SpreadMetres = bestRms, OutlierIndex = odd };
            }

            if (all) return new TargetRuntime { Def = def, Position = p, Placed = true, Triangulated = true, SpreadMetres = rms };

            float widest = 0;
            for (int i = 0; i < rays.Count; i++)
                for (int k = i + 1; k < rays.Count; k++)
                    widest = MathF.Max(widest, Geo.AngleDeg(rays[i].Dir, rays[k].Dir));
            diverging = widest >= 4f; // not parallel, yet they never meet in front of the person
        }

        // The direction is known but not the depth: place it along the line(s) of sight at the assumed distance.
        // If the samples disagree outright, trust only the first rather than averaging two different aims.
        var use = diverging ? rays.Take(1).ToList() : rays;
        var sum = Vector3.Zero;
        foreach (var r in use) sum += r.Origin + r.Dir * (float)def.AssumedDistance;
        return new TargetRuntime { Def = def, Position = sum / use.Count, Placed = true, Diverging = diverging };
    }
}

public sealed class PointingState
{
    public bool RightValid, LeftValid;
    public Ray RightRay, LeftRay;
    /// <summary>Target the user has settled on, or null.</summary>
    public string? LockedId;
    public double LockedSince;
    public Hand Hand;
    /// <summary>Angle between the pointing ray and the nearest target, in degrees.</summary>
    public float AngleDeg = 180f;
    public string? NearestId;
    /// <summary>True only on the frame the lock was acquired.</summary>
    public bool JustLocked;
}

/// <summary>
/// Works out which registered target, if any, the user is pointing at. A target "locks" after the ray has
/// rested on it briefly and stays locked for a short grace period, so the small jolt of snapping your fingers
/// does not lose it.
/// </summary>
public sealed class PointingTracker
{
    private string? _candidate;
    private double _candidateSince;
    private string? _locked;
    private double _lockedSince, _lastOnLocked;
    private Hand _lockedHand;
    private readonly SpeedMeter _meterR = new(3), _meterL = new(3);

    public string? LockedId => _locked;
    public Hand LockedHand => _lockedHand;
    public string? LastLockedId { get; private set; }
    public double LastLockedTime { get; private set; } = double.NegativeInfinity;

    public void Reset()
    {
        _candidate = null;
        _locked = null;
        _meterR.Reset();
        _meterL.Reset();
    }

    public static bool TryRay(BodyFrame f, Hand hand, RayModel model, out Ray ray)
    {
        ray = default;
        var arm = BodyFrame.Arm(hand);
        var originJoint = model switch
        {
            RayModel.ShoulderHand => arm.Shoulder,
            RayModel.ElbowHand => arm.Elbow,
            _ => JointId.Head,
        };
        if (f.State(arm.Hand) != JointTracking.Tracked || f.State(originJoint) == JointTracking.NotTracked) return false;

        Vector3 shoulder = f[arm.Shoulder], elbow = f[arm.Elbow], h = f[arm.Hand], origin = f[originJoint];
        float armLength = (elbow - shoulder).Length() + (h - elbow).Length();
        if (armLength < 0.2f) return false;
        if ((h - shoulder).Length() / armLength < 0.6f) return false; // arm folded up: not pointing
        if (LiftDeg(shoulder, h) < 25f) return false;                 // arm hanging at the side: not pointing
        var dir = h - origin;
        if (dir.Length() < 0.2f) return false;
        ray = new Ray(origin, Vector3.Normalize(dir));
        return true;
    }

    /// <summary>How far the arm is raised away from hanging straight down: 0 = at the side, 90 = horizontal.</summary>
    public static float LiftDeg(Vector3 shoulder, Vector3 hand) => Geo.AngleDeg(hand - shoulder, -Vector3.UnitY);

    public PointingState Update(BodyFrame f, IReadOnlyList<TargetRuntime> targets, Settings s)
    {
        var st = new PointingState();
        double now = f.Time;

        float speedR = _meterR.Push(f[JointId.HandRight], now), speedL = _meterL.Push(f[JointId.HandLeft], now);

        st.RightValid = TryRay(f, Hand.Right, s.PointingModel, out st.RightRay);
        st.LeftValid = TryRay(f, Hand.Left, s.PointingModel, out st.LeftRay);

        // Nearest target by angle, across both hands. A locked target gets a little extra tolerance (hysteresis).
        string? bestId = null;
        float bestAngle = 180f, bestMargin = float.NegativeInfinity;
        Hand bestHand = Hand.Right;
        for (int h = 0; h < 2; h++)
        {
            bool valid = h == 0 ? st.RightValid : st.LeftValid;
            if (!valid || (h == 0 ? speedR : speedL) > 1.2f) continue; // sweeping past is not pointing
            var ray = h == 0 ? st.RightRay : st.LeftRay;
            foreach (var t in targets)
            {
                if (!t.Placed) continue;
                float angle = Geo.AngleDeg(ray.Dir, t.Position - ray.Origin);
                if (angle < st.AngleDeg) { st.AngleDeg = angle; st.NearestId = t.Def.Id; }
                float tol = (float)t.Def.ToleranceDeg * (t.Def.Id == _locked ? 1.3f : 1f);
                float margin = tol - angle;
                if (margin >= 0 && margin > bestMargin)
                {
                    bestMargin = margin; bestId = t.Def.Id; bestAngle = angle; bestHand = (Hand)h;
                }
            }
        }

        if (bestId != _candidate)
        {
            _candidate = bestId;
            _candidateSince = now;
        }

        if (_locked != null && bestId == _locked) _lastOnLocked = now;

        if (bestId != null && bestId != _locked && (now - _candidateSince) * 1000 >= s.LockDelayMs)
        {
            _locked = bestId;
            _lockedSince = now;
            _lastOnLocked = now;
            _lockedHand = bestHand;
            st.JustLocked = true;
        }
        else if (_locked != null && (now - _lastOnLocked) * 1000 > s.LockGraceMs)
        {
            _locked = null;
        }

        if (_locked != null)
        {
            if (bestId == _locked) _lockedHand = bestHand;
            LastLockedId = _locked;
            LastLockedTime = now;
            st.LockedId = _locked;
            st.LockedSince = _lockedSince;
            st.Hand = _lockedHand;
            if (bestId == _locked) st.AngleDeg = bestAngle;
        }
        return st;
    }
}
