using System.Numerics;

namespace KinectController.Core.Recognition;

public enum SliderPhase { Idle, Arming, Active }

/// <summary>Which way the hand slider is being moved, once that is clear.</summary>
public enum SliderAxis { None, Volume, Scrub }

[Flags]
public enum SliderChange { None = 0, Engaged = 1, Moved = 2, Released = 4 }

/// <summary>What the hand slider is doing, for the screen. A new instance each frame; never mutated.</summary>
public sealed class SliderState
{
    public SliderPhase Phase { get; init; }
    public Hand Hand { get; init; }
    /// <summary>While arming: how much of the hold is done, 0 to 1.</summary>
    public float Progress { get; init; }
    /// <summary>The hand is in place and still, but the sensor does not see it open.</summary>
    public bool WaitingForOpen { get; init; }
    public SliderAxis Axis { get; init; }
    /// <summary>Volume: the change as a fraction of the full range. Scrub: seconds.</summary>
    public double Offset { get; init; }
    /// <summary>Where the hand took hold (world space), following the body if it moves.</summary>
    public Vector3 Anchor { get; init; }
    /// <summary>The body's right at the moment it took hold.</summary>
    public Vector3 Right { get; init; }
}

/// <summary>
/// A slider worked with a flat hand. Hold a hand out in front of the chest, open and still, and it takes hold;
/// then up and down is volume and sideways moves through what is playing (to your right is later). Whichever
/// way the hand goes first is the one that counts until it lets go. Close the hand, drop it or pull it back to
/// let go.
///
/// Positions are measured from the top of the chest in the body's own axes, so leaning or stepping does not move
/// the slider; only the arm does. It follows the hand at any speed. Letting go is taken back: closing the hand
/// undoes the instant of closing, and dropping it undoes everything since the hand was last steady, so neither
/// nudges the volume.
/// </summary>
public sealed class HandSlider
{
    // Where a hand has to be to take hold, relative to the top of the chest (metres): in front of the chest,
    // between the belly and the chin. Not hanging, not resting on a desk, not up by the head where poses
    // usually are, not out to the side.
    private const float MinForward = 0.22f, MinUp = -0.27f, MaxUp = 0.18f, MaxSide = 0.45f;
    // ...with the elbow bent. A straight arm is the end of a throw or a push, or pointing at something.
    private const float MaxStraightness = 0.9f;
    // A Kinect v1 cannot see whether a hand is open, so it asks for the hand at chest height and still for
    // longer: that keeps a phone or a cup held in front of you from taking hold.
    private const float MinUpNoShapes = -0.12f;
    private const double HoldNoShapes = 1.0;
    // A flat hand's fingers point roughly forward. Raising the hand tilts them up with the forearm (45-55 degrees
    // near the chin), so only a hand held upright like a "stop" sign is turned away. Averaged, as fingertips jitter.
    private const float StillSpeed = 0.15f, MaxCreep = 0.05f, MaxFingerTiltDeg = 65f;
    private const double OpenShare = 0.5;
    // The first 2.5 cm of movement decides between volume and scrubbing (6 cm if the direction is not clear).
    private const float LockDistance = 0.025f, SureLockDistance = 0.06f, LockRatio = 1.5f;
    private const float MovingSpeed = 0.04f;
    private const float ReleaseForward = 0.10f, ReleaseUp = -0.55f;
    // Letting go by closing the hand: the sensor often misreads a hand in quick motion as closed, so only a hand
    // that has slowed down counts, and the moment of closing is taken back.
    private const int ClosedFrames = 3;
    private const float ClosingSpeed = 0.6f;
    private const double CloseRevertSeconds = 0.1;
    // Letting go by dropping the hand: everything since the hand was last steady was the drop, not the slider.
    private const float SteadySpeed = 0.25f;
    private const double DropLookBackSeconds = 1.2;
    private const double LostSeconds = 0.4, NoAxisSeconds = 3.0, StillSeconds = 6.0;

    private enum TakeBack { Nothing, Closing, Drop }

    private sealed class HandTrack
    {
        public readonly Hand Hand;
        public readonly SpeedMeter Meter = new(4);
        public readonly Queue<(double T, HandPose Pose)> Shapes = new();
        public double Since = double.NaN;
        public Vector3 Start;
        public int ClosedRun;
        /// <summary>Just let go: the hand has to move away (or close) before it can take hold again.</summary>
        public bool Spent;
        public float Progress;
        public bool WaitingForOpen;
        /// <summary>Smoothed angle of the fingers above or below level, in degrees; NaN when not seen.</summary>
        public float Tilt = float.NaN;

        public HandTrack(Hand hand) { Hand = hand; }

        public void Restart()
        {
            Since = double.NaN;
            Shapes.Clear();
            Progress = 0;
            WaitingForOpen = false;
        }
    }

    private readonly HandTrack[] _hands = { new(Hand.Right), new(Hand.Left) };
    private readonly Queue<(double T, double Offset, float Speed)> _history = new();

    private Hand _hand;
    private Vector3 _right = Vector3.UnitX, _chest;
    private Vector2 _anchor; // where the hand took hold, in the slider's plane (body right, up), relative to the chest
    private float _forwardAtHold, _progress;
    private bool _waitingForOpen;
    private double _heldAt, _lastMoved, _lostSince = double.NaN;
    private int _closedRun;

    public SliderPhase Phase { get; private set; }
    public bool Active => Phase == SliderPhase.Active;
    public Hand Hand => _hand;
    public SliderAxis Axis { get; private set; }
    /// <summary>Volume: the change since taking hold as a fraction of the full range. Scrub: seconds.</summary>
    public double Offset { get; private set; }

    /// <summary>Feed one frame of the person being followed.</summary>
    /// <param name="bodyRight">The body's right-hand direction (horizontal).</param>
    /// <param name="handShapes">Whether the sensor can tell an open hand from a closed one.</param>
    /// <param name="mayTakeHold">False just after a gesture, whose last pose can look like a hand held out.</param>
    public SliderChange Update(BodyFrame f, Vector3 bodyRight, PointingState? pointing, SliderSettings s, bool handShapes, bool mayTakeHold = true)
    {
        _chest = f[JointId.SpineShoulder];
        if (Phase == SliderPhase.Active) return Follow(f, s, handShapes);

        var right = Geo.SafeNormalize(new Vector3(bodyRight.X, 0, bodyRight.Z), Vector3.UnitX);
        var forward = Vector3.Cross(Vector3.UnitY, right);
        HandTrack? best = null;
        foreach (var h in _hands)
        {
            if (!Allowed(h.Hand, s.Hand) || !mayTakeHold)
            {
                h.Restart();
                continue;
            }
            Arm(h, f, right, forward, pointing, s, handShapes);
            if (h.Progress > 0 && (best == null || h.Progress > best.Progress)) best = h;
        }

        _progress = best?.Progress ?? 0;
        _waitingForOpen = best?.WaitingForOpen ?? false;
        if (best != null) _hand = best.Hand;
        if (best is { Progress: >= 1f })
        {
            TakeHold(best, f, right, forward);
            return SliderChange.Engaged;
        }
        Phase = best != null ? SliderPhase.Arming : SliderPhase.Idle;
        return SliderChange.None;
    }

    /// <summary>Lets go at once: the person left, a recording started, or the slider was switched off.</summary>
    public SliderChange Cancel()
    {
        bool wasActive = Phase == SliderPhase.Active;
        Phase = SliderPhase.Idle;
        _progress = 0;
        foreach (var h in _hands)
        {
            h.Restart();
            h.Meter.Reset();
            h.ClosedRun = 0;
            h.Spent = false;
        }
        return wasActive ? SliderChange.Released : SliderChange.None;
    }

    public SliderState? Snapshot()
    {
        if (Phase == SliderPhase.Idle) return null;
        var forward = Vector3.Cross(Vector3.UnitY, _right);
        return new SliderState
        {
            Phase = Phase, Hand = _hand, Progress = _progress, WaitingForOpen = _waitingForOpen, Axis = Axis, Offset = Offset,
            Anchor = _chest + _right * _anchor.X + Vector3.UnitY * _anchor.Y + forward * _forwardAtHold, Right = _right,
        };
    }

    private static bool Allowed(Hand hand, SliderHand setting) => setting switch
    {
        SliderHand.Right => hand == Hand.Right,
        SliderHand.Left => hand == Hand.Left,
        _ => true,
    };

    private void Arm(HandTrack h, BodyFrame f, Vector3 right, Vector3 forward, PointingState? pointing, SliderSettings s, bool handShapes)
    {
        var joint = BodyFrame.Arm(h.Hand).Hand;
        if (f.State(joint) != JointTracking.Tracked)
        {
            h.Restart();
            return;
        }
        double now = f.Time;
        var rel = f[joint] - _chest;
        float speed = h.Meter.Push(rel, now);
        var pose = f.HandState(h.Hand);
        h.ClosedRun = pose is HandPose.Closed or HandPose.Lasso ? h.ClosedRun + 1 : 0;

        float ahead = Vector3.Dot(rel, forward), side = Vector3.Dot(rel, right);
        bool inPlace = ahead >= MinForward && rel.Y >= (handShapes ? MinUp : MinUpNoShapes) && rel.Y <= MaxUp && MathF.Abs(side) <= MaxSide
                       && !Straight(f, h.Hand);
        if (!inPlace || h.ClosedRun >= 2) h.Spent = false; // moved away or made a fist: free to take hold again

        // Pointing at a target is pointing, whatever the hand looks like.
        bool pointingWithIt = pointing?.LockedId != null && pointing.Hand == h.Hand;
        float tilt = FingerTilt(f, h.Hand);
        h.Tilt = float.IsNaN(tilt) ? float.NaN : float.IsNaN(h.Tilt) ? tilt : h.Tilt + (tilt - h.Tilt) * 0.3f;
        bool upright = h.Tilt > MaxFingerTiltDeg;
        if (!inPlace || h.Spent || pointingWithIt || h.ClosedRun >= 2 || speed > StillSpeed || upright)
        {
            h.Restart();
            return;
        }

        if (double.IsNaN(h.Since) || (rel - h.Start).Length() > MaxCreep)
        {
            h.Restart();
            h.Since = now;
            h.Start = rel;
        }
        double need = handShapes ? s.HoldSeconds : Math.Max(HoldNoShapes, s.HoldSeconds * 2);
        h.Shapes.Enqueue((now, pose));
        while (h.Shapes.Count > 0 && h.Shapes.Peek().T < now - need) h.Shapes.Dequeue();

        float progress = (float)Math.Min(1.0, (now - h.Since) / Math.Max(0.05, need));
        h.WaitingForOpen = false;
        if (handShapes && progress >= 1f)
        {
            // The Kinect v2 flickers between "open" and "don't know"; most of the hold has to read open.
            int open = 0;
            foreach (var (_, p) in h.Shapes) if (p == HandPose.Open) open++;
            if (open < h.Shapes.Count * OpenShare)
            {
                progress = 0.99f;
                h.WaitingForOpen = true;
            }
        }
        h.Progress = progress;
    }

    private static bool Straight(BodyFrame f, Hand hand)
    {
        var arm = BodyFrame.Arm(hand);
        if (f.State(arm.Elbow) == JointTracking.NotTracked) return false;
        Vector3 shoulder = f[arm.Shoulder], elbow = f[arm.Elbow], h = f[arm.Hand];
        float length = (elbow - shoulder).Length() + (h - elbow).Length();
        return length > 0.2f && (h - shoulder).Length() / length > MaxStraightness;
    }

    /// <summary>How far the fingers point above or below level (degrees), or NaN if the fingertips are not seen.</summary>
    private static float FingerTilt(BodyFrame f, Hand hand)
    {
        var arm = BodyFrame.Arm(hand);
        if (f.State(arm.Tip) != JointTracking.Tracked) return float.NaN; // a Kinect v1 has no fingertips
        var d = f[arm.Tip] - f[arm.Hand];
        float len = d.Length();
        if (len < 0.02f) return float.NaN;
        return MathF.Abs(MathF.Asin(Math.Clamp(d.Y / len, -1f, 1f))) * Geo.Rad2Deg;
    }

    private Vector2 Plane(Vector3 rel) => new(Vector3.Dot(rel, _right), rel.Y);

    private void TakeHold(HandTrack h, BodyFrame f, Vector3 right, Vector3 forward)
    {
        var rel = f[BodyFrame.Arm(h.Hand).Hand] - _chest;
        Phase = SliderPhase.Active;
        _hand = h.Hand;
        _right = right;
        _anchor = Plane(rel);
        _forwardAtHold = Vector3.Dot(rel, forward);
        Axis = SliderAxis.None;
        Offset = 0;
        _heldAt = _lastMoved = f.Time;
        _lostSince = double.NaN;
        _closedRun = 0;
        _history.Clear();
        _progress = 1;
        _waitingForOpen = false;
        foreach (var t in _hands)
        {
            t.Restart();
            if (t != h) t.Meter.Reset(); // not fed while this hand works the slider
        }
    }

    private SliderChange Follow(BodyFrame f, SliderSettings s, bool handShapes)
    {
        var joint = BodyFrame.Arm(_hand).Hand;
        double now = f.Time;
        if (f.State(joint) != JointTracking.Tracked)
        {
            if (double.IsNaN(_lostSince)) _lostSince = now;
            return now - _lostSince > LostSeconds ? LetGo(now, TakeBack.Drop) : SliderChange.None;
        }
        _lostSince = double.NaN;

        var rel = f[joint] - _chest;
        float speed = _hands[(int)_hand].Meter.Push(rel, now);
        if (speed > MovingSpeed) _lastMoved = now;

        // The slider follows the hand at any speed: a quick flick up is a quick turn up.
        var d = Plane(rel) - _anchor;
        if (Axis == SliderAxis.None) Axis = Decide(d, s);
        double offset = Axis switch
        {
            SliderAxis.Volume => d.Y / Math.Max(0.05, s.VolumeTravelCm / 100.0),
            SliderAxis.Scrub => d.X * s.ScrubSecondsPer10Cm * 10.0,
            _ => 0,
        };
        _history.Enqueue((now, offset, speed));
        while (_history.Count > 0 && _history.Peek().T < now - DropLookBackSeconds - 0.2) _history.Dequeue();

        var change = SliderChange.None;
        if (offset != Offset)
        {
            Offset = offset;
            change = SliderChange.Moved;
        }

        var pose = f.HandState(_hand);
        if (pose is not (HandPose.Closed or HandPose.Lasso)) _closedRun = 0;
        else if (speed < ClosingSpeed) _closedRun++; // in quick motion a "closed" reading is not trusted either way
        var forward = Vector3.Cross(Vector3.UnitY, _right);
        if (handShapes && _closedRun >= ClosedFrames) return change | LetGo(now, TakeBack.Closing);
        if (Vector3.Dot(rel, forward) < ReleaseForward || rel.Y < ReleaseUp) return change | LetGo(now, TakeBack.Drop);
        if (Axis == SliderAxis.None && now - _heldAt > NoAxisSeconds) return change | LetGo(now, TakeBack.Nothing);
        if (now - _lastMoved > StillSeconds) return change | LetGo(now, TakeBack.Nothing);
        return change;
    }

    private static SliderAxis Decide(Vector2 d, SliderSettings s)
    {
        float ax = MathF.Abs(d.X), ay = MathF.Abs(d.Y);
        if (!s.Scrub) return s.Volume && ay >= LockDistance ? SliderAxis.Volume : SliderAxis.None;
        if (!s.Volume) return ax >= LockDistance ? SliderAxis.Scrub : SliderAxis.None;
        if (MathF.Max(ax, ay) < LockDistance) return SliderAxis.None;
        bool clear = MathF.Max(ax, ay) >= LockRatio * MathF.Min(ax, ay);
        if (!clear && d.Length() < SureLockDistance) return SliderAxis.None;
        return ay >= ax ? SliderAxis.Volume : SliderAxis.Scrub;
    }

    private SliderChange LetGo(double now, TakeBack takeBack)
    {
        var change = SliderChange.Released;
        if (takeBack != TakeBack.Nothing && Axis != SliderAxis.None && _history.Count > 0)
        {
            var h = _history.ToArray(); // oldest first
            double target = Offset;
            if (takeBack == TakeBack.Closing)
            {
                // Closing the hand moves it a little; the moment of closing was not meant for the slider.
                foreach (var (t, o, _) in h)
                {
                    if (t > now - CloseRevertSeconds) break;
                    target = o;
                }
            }
            else
            {
                // Back to the last moment the hand was steady before it dropped: a couple of frames into that
                // steady spell, since the speed is measured over the frames just before.
                int first = Array.FindIndex(h, e => e.T >= now - DropLookBackSeconds);
                int i = h.Length - 1;
                while (i >= first && h[i].Speed > SteadySpeed) i--;
                if (i < first) target = h[first].Offset; // never steady in that time: back as far as it looks
                else
                {
                    int j = i;
                    while (j > first && i - j < 2 && h[j - 1].Speed <= SteadySpeed) j--;
                    target = h[j].Offset;
                }
            }
            if (target != Offset)
            {
                Offset = target;
                change |= SliderChange.Moved;
            }
        }
        Phase = SliderPhase.Idle;
        _progress = 0;
        _hands[(int)_hand].Spent = true;
        foreach (var h in _hands) h.Restart();
        return change;
    }
}
