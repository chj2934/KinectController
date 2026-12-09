using System.Diagnostics;
using System.Numerics;
using KinectController.Core.Recognition;

namespace KinectController.Core;

public interface IActionRunner
{
    /// <summary>Runs one action and returns a short description of what happened. Throws on failure.</summary>
    Task<string> ExecuteAsync(ActionDef action, CancellationToken ct = default);
}

public enum LogKind { Info, Trigger, Action, Error }

public sealed class LogEntry
{
    public DateTime When { get; init; } = DateTime.Now;
    public LogKind Kind { get; init; }
    public required string Text { get; init; }
    /// <summary>For a recognised gesture: the frames that matched, so the user can mark it as a false trigger.</summary>
    public GestureExample? Window { get; init; }
    public string? GestureId { get; init; }
}

/// <summary>Everything the screen needs to draw one frame. Replaced wholesale each sensor frame; never mutated.</summary>
public sealed class LiveState
{
    public double Time;
    public BodyFrame? Body;
    public IReadOnlyList<BodyFrame> Others = Array.Empty<BodyFrame>();
    public Vector3 Facing;
    public PointingState? Pointing;
    public GestureMeter[] Meters = Array.Empty<GestureMeter>();
    public float SnapLevelDb = -90, SnapFloorDb = -90;
    public double LastSnapTime = double.NegativeInfinity;
    public double ProcessMicros, ProcessMicrosMax, FramesPerSecond;
}

/// <summary>
/// The heart of the app: takes skeleton frames and microphone audio in, runs gesture recognition, pointing and
/// snap detection, matches the results against the user's rules and fires the actions. Knows nothing about
/// the Kinect or the UI, so it can be driven by recorded or synthetic input in tests.
/// </summary>
public sealed class ControllerEngine
{
    private const int HistorySize = 512; // ~17 s of frames; must be a power of two
    private const double SnapBeforeLockSeconds = 0.3;

    private readonly object _gate = new();
    private readonly ConfigStore _store;
    private readonly IActionRunner _actions;
    private readonly IFeedback _feedback;

    private readonly FeatureExtractor _fx = new();
    private readonly GestureRecognizer _recognizer = new();
    private readonly PointingTracker _pointing = new();
    private readonly SnapDetector _snap = new();
    private readonly float[] _feat = new float[FeatureExtractor.Dim];
    private readonly BodyFrame?[] _history = new BodyFrame?[HistorySize];
    private readonly List<SnapEvent> _snapEvents = new();
    private readonly List<GestureMeter> _meters = new();
    private readonly Dictionary<string, double> _lastFired = new();
    private List<TargetRuntime> _targets = new();
    private List<GestureModel> _models = new();
    private List<Rule> _rules = new();

    private int _frame;
    private ulong _bodyId;
    private double _lastBodyTime = double.NegativeInfinity, _lastSnapTime = double.NegativeInfinity, _now;
    private bool _snapUsed = true, _dwellFired, _sawOpen;
    private double _procAvg, _procMax, _fps, _lastFrameTime, _statsReset;
    private volatile LiveState _live = new();

    public GestureRecorder? Recorder { get; private set; }
    public TargetCapture? Capture { get; private set; }
    public List<SnapEvent>? SnapCalibration { get; private set; }

    /// <summary>When false, triggers are still detected and logged but no actions run.</summary>
    public bool Armed { get; set; } = true;

    /// <summary>
    /// Whether the sensor in use can tell an open hand from a closed one (a Kinect v1 cannot). When it cannot,
    /// gestures are re-learnt without hand shape. Set it from the thread that edits the configuration.
    /// </summary>
    public bool HandShapesVisible
    {
        get => _handShapes;
        set
        {
            if (_handShapes == value) return;
            _handShapes = value;
            Rebuild();
        }
    }
    private bool _handShapes = true;

    public event Action<LogEntry>? Logged;

    public AppConfig Config => _store.Config;
    public IReadOnlyList<TargetRuntime> Targets => _targets;
    public IReadOnlyList<GestureModel> Models => _models;
    public LiveState Live => _live;

    public ControllerEngine(ConfigStore store, IActionRunner actions, IFeedback feedback)
    {
        _store = store; _actions = actions; _feedback = feedback;
        Armed = store.Config.Settings.StartArmed;
        Rebuild();
    }

    /// <summary>Re-learns gestures and re-places targets after the configuration changed.</summary>
    public void Rebuild()
    {
        var cfg = _store.Config;
        bool handShapes = _handShapes;
        var models = cfg.Gestures.Select(g => GestureTrainer.Build(g, _store.Data(g.Id), handShapes)).ToList();
        var targets = cfg.Targets.Select(t => TargetRuntime.Solve(t, cfg.Settings.PointingModel)).ToList();
        // The sensor thread works from its own copy of the rules, so editing them in the UI can never race it.
        var rules = ConfigStore.Clone(cfg.Rules);
        lock (_gate)
        {
            _rules = rules;
            _models = models;
            _targets = targets;
            _recognizer.SetModels(models);
            _snap.Settings = cfg.Settings.Snap;
        }
    }

    public GestureRecorder StartRecording(GestureKind kind)
    {
        var s = _store.Config.Settings;
        var rec = new GestureRecorder(kind, s.ExamplesPerSession, s.CountdownSeconds, _feedback);
        lock (_gate) { Capture?.Cancel(); Capture = null; Recorder?.Cancel(); Recorder = rec; }
        return rec;
    }

    public TargetCapture StartCapture()
    {
        var cap = new TargetCapture(_store.Config.Settings.CountdownSeconds, _feedback);
        lock (_gate) { Recorder?.Cancel(); Recorder = null; Capture?.Cancel(); Capture = cap; }
        return cap;
    }

    public void StartSnapCalibration()
    {
        lock (_gate) { SnapCalibration = new List<SnapEvent>(); _snap.Calibrating = true; }
    }

    public IReadOnlyList<SnapEvent> StopSnapCalibration()
    {
        lock (_gate)
        {
            var r = SnapCalibration ?? new List<SnapEvent>();
            SnapCalibration = null;
            _snap.Calibrating = false;
            return r;
        }
    }

    /// <summary>Feed one sensor frame. <paramref name="body"/> is the person being followed, or null if nobody is in view.</summary>
    public void OnBodyFrame(BodyFrame? body, double now, IReadOnlyList<BodyFrame>? others = null)
    {
        long t0 = Stopwatch.GetTimestamp();
        List<Action>? deferred = null;

        lock (_gate)
        {
            _now = now;
            if (Recorder is { Active: false }) Recorder = null;
            if (Capture is { Active: false }) Capture = null;
            bool training = Recorder != null || Capture != null;

            PointingState? ps = null;
            if (body == null)
            {
                if (now - _lastBodyTime > 0.5 && _bodyId != 0) ResetTracking(0);
                Recorder?.Push(null, now);
                Capture?.Push(null, now);
            }
            else
            {
                if (body.TrackingId != _bodyId) ResetTracking(body.TrackingId);
                _lastBodyTime = now;
                int idx = ++_frame;
                _history[idx & (HistorySize - 1)] = body;
                _fx.Extract(body, _feat);

                Recorder?.Push(body, now);
                Capture?.Push(body, now);

                var hit = _recognizer.Push(_feat, idx, now);
                ps = _pointing.Update(body, _targets, _store.Config.Settings);
                if (!training)
                {
                    if (hit != null) HandleGesture(hit, ref deferred);
                    HandlePointing(ps, body, ref deferred);
                }
            }

            _recognizer.CopyMeters(_meters);

            double micros = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            _procAvg += (micros - _procAvg) * 0.05;
            if (now - _statsReset > 5) { _statsReset = now; _procMax = 0; }
            _procMax = Math.Max(_procMax, micros);
            if (_lastFrameTime > 0 && now > _lastFrameTime) _fps += (1.0 / (now - _lastFrameTime) - _fps) * 0.1;
            _lastFrameTime = now;

            _live = new LiveState
            {
                Time = now, Body = body, Others = others ?? Array.Empty<BodyFrame>(), Facing = _fx.Forward, Pointing = ps,
                Meters = _meters.ToArray(), SnapLevelDb = _snap.LevelDb, SnapFloorDb = _snap.FloorDb,
                LastSnapTime = _lastSnapTime, ProcessMicros = _procAvg, ProcessMicrosMax = _procMax, FramesPerSecond = _fps,
            };
        }

        // Logging and action dispatch happen outside the lock so a slow listener can never stall recognition.
        if (deferred != null) foreach (var a in deferred) a();
    }

    /// <summary>Feed microphone audio (16 kHz mono). <paramref name="endTime"/> is the clock time of the last sample.</summary>
    public void OnAudio(ReadOnlySpan<float> samples, double endTime)
    {
        List<Action>? deferred = null;
        lock (_gate)
        {
            _snapEvents.Clear();
            _snap.Process(samples, endTime, _snapEvents);
            foreach (var ev in _snapEvents)
            {
                _lastSnapTime = endTime;
                if (SnapCalibration != null) { SnapCalibration.Add(ev); continue; }
                if (Recorder != null || Capture != null) continue;

                var s = _store.Config.Settings;
                string? target = _pointing.LockedId
                    ?? ((endTime - _pointing.LastLockedTime) * 1000 <= s.LockGraceMs ? _pointing.LastLockedId : null);
                if (target != null)
                {
                    _snapUsed = true;
                    FirePoint(target, ConfirmKind.Snap, ref deferred);
                }
                else
                {
                    _snapUsed = false; // may still count if a lock lands in the next instant
                }
            }
        }
        if (deferred != null) foreach (var a in deferred) a();
    }

    private string? TargetName(string id) => _targets.FirstOrDefault(t => t.Def.Id == id)?.Def.Name;

    private void ResetTracking(ulong id)
    {
        _bodyId = id;
        _fx.Reset();
        _recognizer.Reset();
        _pointing.Reset();
    }

    private void HandlePointing(PointingState ps, BodyFrame body, ref List<Action>? deferred)
    {
        var s = _store.Config.Settings;
        if (ps.JustLocked)
        {
            _dwellFired = false;
            _sawOpen = false;
            if (s.LockSound && s.FeedbackSounds) _feedback.Play(Cue.Lock);
            if (!_snapUsed && _now - _lastSnapTime <= SnapBeforeLockSeconds)
            {
                _snapUsed = true;
                FirePoint(ps.LockedId!, ConfirmKind.Snap, ref deferred);
            }
        }
        if (ps.LockedId == null) return;

        if (!_dwellFired && _now - ps.LockedSince >= s.DwellSeconds)
        {
            _dwellFired = true;
            FirePoint(ps.LockedId, ConfirmKind.Dwell, ref deferred);
        }

        var hand = body.HandState(ps.Hand);
        if (hand == HandPose.Open) _sawOpen = true;
        else if (hand == HandPose.Closed && _sawOpen)
        {
            _sawOpen = false;
            FirePoint(ps.LockedId, ConfirmKind.Grip, ref deferred);
        }
    }

    private void FirePoint(string targetId, ConfirmKind confirm, ref List<Action>? deferred)
    {
        var rules = _rules.Where(r => r.Enabled && r.Trigger == TriggerKind.Point && r.TargetId == targetId && r.Confirm == confirm).ToList();
        string name = TargetName(targetId) ?? "target";
        if (rules.Count == 0)
        {
            // Dwell and grip happen incidentally all the time; only a snap with no rule is worth mentioning.
            if (confirm == ConfirmKind.Snap) Defer(ref deferred, LogKind.Info, $"Snap while pointing at “{name}” (no rule uses it)");
            return;
        }
        string what = confirm switch
        {
            ConfirmKind.Snap => $"Pointed at “{name}” and snapped",
            ConfirmKind.Dwell => $"Pointed at “{name}” and held",
            _ => $"Pointed at “{name}” and closed hand",
        };
        foreach (var r in rules) RunRule(r, what, null, ref deferred);
    }

    private void HandleGesture(GestureHit hit, ref List<Action>? deferred)
    {
        var model = _models.FirstOrDefault(m => m.Def.Id == hit.GestureId);
        var (aimId, aimAngle) = EstimateAim(hit, model);
        string? aimName = aimId == null ? null : TargetName(aimId);

        var window = CopyWindow(hit.StartFrame, hit.EndFrame);
        string what = $"Gesture “{hit.Name}”" + (aimName != null ? $" aimed at “{aimName}”" : "")
                      + $" · match {MatchPercent(hit.Score, hit.Threshold)}%";

        var candidates = _rules.Where(r => r.Enabled && r.Trigger == TriggerKind.Gesture && r.GestureId == hit.GestureId).ToList();
        var aimed = candidates.Where(r => r.TargetId != null && r.TargetId == aimId).ToList();
        var chosen = aimed.Count > 0 ? aimed : candidates.Where(r => r.TargetId == null).ToList();

        if (chosen.Count == 0)
        {
            string why = candidates.Count == 0 ? "no rule uses it" : "not aimed at a target any rule expects";
            Defer(ref deferred, LogKind.Info, $"{what} ({why})", window, hit.GestureId);
            return;
        }
        foreach (var r in chosen) RunRule(r, what, (window, hit.GestureId), ref deferred);
    }

    /// <summary>Score as a rough percentage: 100% is a perfect match, 50% is right at the threshold.</summary>
    public static int MatchPercent(float score, float threshold) =>
        float.IsInfinity(score) ? 0 : (int)Math.Round(Math.Clamp(1f - 0.5f * score / threshold, 0f, 1f) * 100);

    private void RunRule(Rule rule, string what, (GestureExample? Window, string GestureId)? gesture, ref List<Action>? deferred)
    {
        if (_lastFired.TryGetValue(rule.Id, out var last) && _now - last < rule.CooldownSeconds) return;
        _lastFired[rule.Id] = _now;

        bool armed = Armed;
        Defer(ref deferred, LogKind.Trigger, armed ? $"{what} → {rule.Name}" : $"{what} → {rule.Name} (paused, nothing run)",
            gesture?.Window, gesture?.GestureId);
        if (!armed) return;

        var actions = rule.Actions.ToList();
        var settings = _store.Config.Settings;
        (deferred ??= new()).Add(() => _ = Task.Run(async () =>
        {
            bool ok = true;
            foreach (var a in actions)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    string result = await _actions.ExecuteAsync(a).ConfigureAwait(false);
                    Logged?.Invoke(new LogEntry { Kind = LogKind.Action, Text = $"{result} · {sw.ElapsedMilliseconds} ms" });
                }
                catch (Exception e)
                {
                    ok = false;
                    Logged?.Invoke(new LogEntry { Kind = LogKind.Error, Text = $"{a.Describe()} failed: {e.Message}" });
                }
            }
            if (settings.FeedbackSounds) _feedback.Play(ok ? Cue.Fire : Cue.Error);
        }));
    }

    private void Defer(ref List<Action>? deferred, LogKind kind, string text, GestureExample? window = null, string? gestureId = null)
    {
        var entry = new LogEntry { Kind = kind, Text = text, Window = window, GestureId = gestureId };
        (deferred ??= new()).Add(() => Logged?.Invoke(entry));
    }

    public void Log(LogKind kind, string text) => Logged?.Invoke(new LogEntry { Kind = kind, Text = text });

    private GestureExample? CopyWindow(int start, int end)
    {
        start = Math.Max(start, end - HistorySize + 2);
        var frames = new List<BodyFrame>();
        for (int i = start; i <= end; i++)
        {
            var f = _history[i & (HistorySize - 1)];
            if (f != null) frames.Add(f);
        }
        return frames.Count >= GestureTrainer.MinFrames ? GestureExample.From(frames, negative: true) : null;
    }

    /// <summary>
    /// Which target was a gesture thrown or pushed towards? Judged by where the arm ends up pointing when the
    /// gesture completes (shoulder to hand), using whichever hand finished raised furthest from the side.
    /// </summary>
    private (string? Id, float Angle) EstimateAim(GestureHit hit, GestureModel? model)
    {
        if (_targets.Count == 0) return (null, 180f);
        var end = _history[hit.EndFrame & (HistorySize - 1)];
        if (end == null) return (null, 180f);

        bool right = model?.Focus.Contains(BodyPart.RightArm) ?? true, left = model?.Focus.Contains(BodyPart.LeftArm) ?? true;
        Hand active = left && !right ? Hand.Left : Hand.Right;
        if (right == left || model?.Def.Mirror == true)
        {
            float liftR = PointingTracker.LiftDeg(end[JointId.ShoulderRight], end[JointId.HandRight]);
            float liftL = PointingTracker.LiftDeg(end[JointId.ShoulderLeft], end[JointId.HandLeft]);
            active = liftL > liftR ? Hand.Left : Hand.Right;
        }
        var arm = BodyFrame.Arm(active);
        Vector3 origin = end[arm.Shoulder], dir = end[arm.Hand] - origin;

        string? bestId = null;
        float best = 180f;
        foreach (var t in _targets)
        {
            if (!t.Placed) continue;
            float angle = Geo.AngleDeg(dir, t.Position - origin);
            if (angle < best) { best = angle; bestId = t.Def.Id; }
        }
        return best <= _store.Config.Settings.AimToleranceDeg ? (bestId, best) : (null, best);
    }
}
