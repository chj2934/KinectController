using System.Numerics;

namespace KinectController.Core;

public enum Cue { Tick, Go, Captured, Done, Cancel, Lock, Fire, Error }

/// <summary>Audible feedback, so the app can be used from across the room without looking at the screen.</summary>
public interface IFeedback
{
    void Play(Cue cue);
}

public sealed class NullFeedback : IFeedback
{
    public void Play(Cue cue) { }
}

public enum RecPhase { Countdown, Settle, WaitMotion, Capturing, Captured, Finished, Cancelled }

/// <summary>
/// Guides the user through demonstrating a gesture several times and cuts each demonstration out of the
/// stream automatically: it waits for stillness, beeps, records from the first movement until the user
/// freezes again, and trims the still parts off both ends.
/// </summary>
public sealed class GestureRecorder
{
    private const float StartSpeed = 0.45f, StillSpeed = 0.2f;
    // A take ends only after 0.9 s of stillness. Real gestures often pause part-way (hands up to the ears, then
    // throw); with a shorter wait those takes were cut in half and no two demonstrations matched.
    private const double SettleSeconds = 0.4, EndStillSeconds = 0.9, MaxSeconds = 8, PoseSeconds = 1.0, PauseSeconds = 1.0;
    private const int PreRoll = 6, TailFrames = 3;

    private readonly GestureKind _kind;
    private readonly IFeedback _fb;
    private readonly double _countdown;
    private readonly Queue<BodyFrame> _pre = new();
    private readonly List<BodyFrame> _cap = new();
    private double _phaseStart = double.NaN, _stillSince = double.NaN, _lastMoving;
    private int _lastMovingIndex, _fastFrames, _lastTick = int.MaxValue;
    private readonly SpeedMeter[] _meters = { new(4), new(4), new(4), new(4), new(4), new(4) };
    private float _speed;

    public RecPhase Phase { get; private set; } = RecPhase.Countdown;
    public int Total { get; }
    public int Done => Examples.Count;
    public double SecondsLeft { get; private set; }
    public bool BodyVisible { get; private set; }
    public List<GestureExample> Examples { get; } = new();
    public bool Active => Phase is not (RecPhase.Finished or RecPhase.Cancelled);

    /// <summary>Raised whenever the phase or progress changes. May be raised on the sensor thread.</summary>
    public event Action? Changed;

    public GestureRecorder(GestureKind kind, int count, double countdownSeconds, IFeedback feedback)
    {
        _kind = kind; Total = Math.Max(1, count); _countdown = countdownSeconds; _fb = feedback;
        SecondsLeft = countdownSeconds;
    }

    public void Cancel()
    {
        if (!Active) return;
        Phase = RecPhase.Cancelled;
        _fb.Play(Cue.Cancel);
        Changed?.Invoke();
    }

    /// <summary>Stop early and keep the examples captured so far.</summary>
    public void Finish()
    {
        if (!Active) return;
        Phase = RecPhase.Finished;
        _fb.Play(Cue.Done);
        Changed?.Invoke();
    }

    public void Push(BodyFrame? f, double now)
    {
        if (!Active) return;
        if (double.IsNaN(_phaseStart)) _phaseStart = now;

        bool wasVisible = BodyVisible;
        BodyVisible = f != null;
        UpdateSpeed(f);

        switch (Phase)
        {
            case RecPhase.Countdown:
            {
                double left = _countdown - (now - _phaseStart);
                SecondsLeft = Math.Max(0, left);
                int whole = (int)Math.Ceiling(left);
                if (whole < _lastTick && whole is >= 1 and <= 3) _fb.Play(Cue.Tick);
                if (whole != _lastTick) { _lastTick = whole; Changed?.Invoke(); }
                if (left <= 0) Enter(RecPhase.Settle, now);
                break;
            }

            case RecPhase.Settle:
                if (f == null || _speed > StillSpeed) _stillSince = double.NaN;
                else if (double.IsNaN(_stillSince)) _stillSince = now;
                if (!double.IsNaN(_stillSince) && now - _stillSince >= SettleSeconds)
                {
                    _fb.Play(Cue.Go);
                    _pre.Clear(); _cap.Clear(); _fastFrames = 0;
                    Enter(_kind == GestureKind.Pose ? RecPhase.Capturing : RecPhase.WaitMotion, now);
                }
                else if (wasVisible != BodyVisible) Changed?.Invoke();
                break;

            case RecPhase.WaitMotion:
                if (f == null) { Enter(RecPhase.Settle, now); break; }
                _pre.Enqueue(f);
                while (_pre.Count > PreRoll) _pre.Dequeue();
                _fastFrames = _speed > StartSpeed ? _fastFrames + 1 : 0;
                if (_fastFrames >= 2)
                {
                    _cap.AddRange(_pre);
                    _lastMoving = now; _lastMovingIndex = _cap.Count - 1;
                    Enter(RecPhase.Capturing, now);
                }
                break;

            case RecPhase.Capturing:
                if (f == null) { Enter(RecPhase.Settle, now); break; } // lost tracking mid-gesture: redo this one
                _cap.Add(f);
                if (_kind == GestureKind.Pose)
                {
                    if (_speed > StillSpeed * 1.5f) { Enter(RecPhase.Settle, now); break; }
                    if (now - _phaseStart >= PoseSeconds) Complete(now, _cap.Count);
                    break;
                }
                if (_speed > StillSpeed) { _lastMoving = now; _lastMovingIndex = _cap.Count - 1; }
                if (now - _lastMoving >= EndStillSeconds || now - _phaseStart >= MaxSeconds)
                    Complete(now, Math.Min(_cap.Count, _lastMovingIndex + 1 + TailFrames));
                break;

            case RecPhase.Captured:
                if (now - _phaseStart >= PauseSeconds)
                {
                    if (Done >= Total) { _fb.Play(Cue.Done); Enter(RecPhase.Finished, now); }
                    else Enter(RecPhase.Settle, now);
                }
                break;
        }
    }

    private void Complete(double now, int keep)
    {
        if (keep < Recognition.GestureTrainer.MinFrames + 2)
        {
            Enter(RecPhase.Settle, now); // a twitch, not a gesture
            return;
        }
        Examples.Add(GestureExample.From(_cap.Take(keep)));
        _fb.Play(Cue.Captured);
        Enter(RecPhase.Captured, now);
    }

    private void Enter(RecPhase phase, double now)
    {
        Phase = phase;
        _phaseStart = now;
        _stillSince = double.NaN;
        Changed?.Invoke();
    }

    private void UpdateSpeed(BodyFrame? f)
    {
        if (f == null)
        {
            foreach (var m in _meters) m.Reset();
            _speed = 0;
            return;
        }
        // Speeds are measured relative to the chest or hips, so walking into position does not look like a gesture.
        // Hands and head are always watched; the lean of the body and the feet only when the sensor really sees them.
        Vector3 chest = f[JointId.SpineShoulder], hips = f[JointId.SpineBase];
        double t = f.Time;
        float speed = MathF.Max(_meters[0].Push(f[JointId.HandRight] - chest, t), _meters[1].Push(f[JointId.HandLeft] - chest, t));
        speed = MathF.Max(speed, _meters[2].Push(f[JointId.Head] - chest, t));
        bool hipsSeen = f.State(JointId.SpineBase) == JointTracking.Tracked;
        if (hipsSeen) speed = MathF.Max(speed, _meters[3].Push(chest - hips, t)); else _meters[3].Reset();
        if (hipsSeen && f.State(JointId.AnkleRight) == JointTracking.Tracked) speed = MathF.Max(speed, _meters[4].Push(f[JointId.AnkleRight] - hips, t)); else _meters[4].Reset();
        if (hipsSeen && f.State(JointId.AnkleLeft) == JointTracking.Tracked) speed = MathF.Max(speed, _meters[5].Push(f[JointId.AnkleLeft] - hips, t)); else _meters[5].Reset();
        _speed = speed;
    }
}

public enum CapPhase { Countdown, Aim, Averaging, Done, Cancelled }

/// <summary>
/// Captures one "I am pointing at the target from here" sample: waits for the user to hold a steady
/// pointing pose, then averages a second of joint positions to wash out sensor jitter.
/// </summary>
public sealed class TargetCapture
{
    private const double AverageSeconds = 1.0;
    private const float SteadySpeed = 0.15f, BreakSpeed = 0.3f;

    private readonly IFeedback _fb;
    private readonly double _countdown;
    private double _phaseStart = double.NaN;
    private int _lastTick = int.MaxValue;
    private Hand _hand;
    private Vector3 _head, _shoulder, _elbow, _handSum;
    private readonly SpeedMeter _meter = new(5);
    private float _speed = 1f;
    private int _n, _steadyFrames;

    public CapPhase Phase { get; private set; } = CapPhase.Countdown;
    public double SecondsLeft { get; private set; }
    public double Progress { get; private set; }
    public bool ArmRaised { get; private set; }
    public PointSample? Result { get; private set; }
    public bool Active => Phase is not (CapPhase.Done or CapPhase.Cancelled);

    public event Action? Changed;

    public TargetCapture(double countdownSeconds, IFeedback feedback)
    {
        _countdown = countdownSeconds; _fb = feedback; SecondsLeft = countdownSeconds;
    }

    public void Cancel()
    {
        if (!Active) return;
        Phase = CapPhase.Cancelled;
        _fb.Play(Cue.Cancel);
        Changed?.Invoke();
    }

    public void Push(BodyFrame? f, double now)
    {
        if (!Active) return;
        if (double.IsNaN(_phaseStart)) _phaseStart = now;

        if (Phase == CapPhase.Countdown)
        {
            double left = _countdown - (now - _phaseStart);
            SecondsLeft = Math.Max(0, left);
            int whole = (int)Math.Ceiling(left);
            if (whole < _lastTick && whole is >= 1 and <= 3) _fb.Play(Cue.Tick);
            if (whole != _lastTick) { _lastTick = whole; Changed?.Invoke(); }
            if (left <= 0) { _fb.Play(Cue.Go); Enter(CapPhase.Aim, now); }
            return;
        }

        if (f == null)
        {
            _meter.Reset(); _steadyFrames = 0;
            if (Phase == CapPhase.Averaging) Enter(CapPhase.Aim, now);
            if (ArmRaised) { ArmRaised = false; Changed?.Invoke(); }
            return;
        }

        // The pointing hand is whichever arm is lifted further away from hanging at the side.
        float liftR = Recognition.PointingTracker.LiftDeg(f[JointId.ShoulderRight], f[JointId.HandRight]);
        float liftL = Recognition.PointingTracker.LiftDeg(f[JointId.ShoulderLeft], f[JointId.HandLeft]);
        var hand = liftR >= liftL ? Hand.Right : Hand.Left;
        var arm = BodyFrame.Arm(hand);
        var pos = f[arm.Hand];
        bool raised = MathF.Max(liftR, liftL) > 35f && Recognition.PointingTracker.TryRay(f, hand, RayModel.ShoulderHand, out _);

        bool handChanged = hand != _hand;
        _hand = hand;
        if (handChanged) { _meter.Reset(); _steadyFrames = 0; }
        _speed = _meter.Push(pos, f.Time);
        _steadyFrames = raised && _speed < SteadySpeed ? _steadyFrames + 1 : 0;

        if (raised != ArmRaised) { ArmRaised = raised; Changed?.Invoke(); }

        if (Phase == CapPhase.Aim)
        {
            if (_steadyFrames >= 6) // the arm has been up and still for a fifth of a second
            {
                _n = 0; _head = _shoulder = _elbow = _handSum = Vector3.Zero;
                Enter(CapPhase.Averaging, now);
            }
            return;
        }

        // Averaging
        if (!raised || handChanged || _speed > BreakSpeed)
        {
            Progress = 0;
            Enter(CapPhase.Aim, now);
            return;
        }
        _head += f[JointId.Head]; _shoulder += f[arm.Shoulder]; _elbow += f[arm.Elbow]; _handSum += pos;
        _n++;
        double p = Math.Min(1, (now - _phaseStart) / AverageSeconds);
        if (p - Progress >= 0.1 || p >= 1) { Progress = p; Changed?.Invoke(); }
        if (p >= 1 && _n >= 10)
        {
            Result = new PointSample
            {
                Head = PointSample.A(_head / _n), Shoulder = PointSample.A(_shoulder / _n),
                Elbow = PointSample.A(_elbow / _n), Hand = PointSample.A(_handSum / _n),
            };
            _fb.Play(Cue.Captured);
            Enter(CapPhase.Done, now);
        }
    }

    private void Enter(CapPhase phase, double now)
    {
        Phase = phase;
        _phaseStart = now;
        Changed?.Invoke();
    }
}
