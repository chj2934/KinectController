using System.Collections.Concurrent;
using System.Numerics;
using KinectController.Core;
using KinectController.Core.Simulation;

namespace KinectController.Tests;

/// <summary>A synthetic person on a 30 fps clock, passed through the same joint smoothing as the live sensor.</summary>
internal sealed class Stage
{
    public const double Dt = 1.0 / 30;
    public readonly SyntheticBody Body;
    private readonly BodySmoother _smoother = new();
    public double T;
    /// <summary>False for raw sensor frames, when what they are fed to does its own smoothing.</summary>
    public bool Smooth = true;

    public Stage(int seed, float x = 0f, float z = 2.5f, float yaw = 0f, double startTime = 0, Action<SyntheticBody>? setup = null)
    {
        Body = new SyntheticBody(seed) { Position = new Vector3(x, 0, z), Yaw = yaw };
        setup?.Invoke(Body);
        T = startTime;
    }

    private BodyFrame Next()
    {
        var f = Body.Frame(T);
        if (Smooth) _smoother.Apply(f);
        T += Dt;
        return f;
    }

    public List<BodyFrame> Hold(double seconds)
    {
        var list = new List<BodyFrame>();
        for (int i = 0; i < (int)Math.Round(seconds / Dt); i++) list.Add(Next());
        return list;
    }

    public List<BodyFrame> Perform(Motion m, double holdAfter = 0)
    {
        var list = new List<BodyFrame>();
        int n = (int)Math.Ceiling(m.Duration / Dt);
        for (int i = 1; i <= n; i++)
        {
            m.Apply(Body, i * Dt);
            list.Add(Next());
        }
        list.AddRange(Hold(holdAfter));
        return list;
    }

    /// <summary>Glide both hands from wherever they are to the given offsets.</summary>
    public List<BodyFrame> MoveTo(Vector3 right, Vector3 left, double seconds = 0.6, HandPose grip = HandPose.Open)
    {
        var m = new Motion().Add(0, Body.RightHand, Body.LeftHand, Body.RightGrip, Body.LeftGrip).Add(seconds, right, left, grip, grip);
        return Perform(m);
    }

    public List<BodyFrame> Rest(double seconds = 0.6) => MoveTo(SyntheticBody.RestRight, SyntheticBody.RestLeft, seconds);

    /// <summary>A demonstration cut the way the recorder cuts it: a few still frames, the movement, a short tail.</summary>
    public GestureExample Demonstrate(Motion m)
    {
        var frames = Hold(0.2);
        frames.AddRange(Perform(m, 0.1));
        var e = GestureExample.From(frames);
        Rest();
        Hold(0.3);
        return e;
    }
}

internal sealed class FakeRunner : IActionRunner
{
    public readonly ConcurrentQueue<string> Ran = new();

    public Task<string> ExecuteAsync(ActionDef action, CancellationToken ct = default)
    {
        Ran.Enqueue(action.Keys ?? action.Kind.ToString());
        return Task.FromResult("ran " + action.Keys);
    }

    public bool WaitFor(int count) => SpinWait.SpinUntil(() => Ran.Count >= count, 3000);
}

internal sealed class World : IDisposable
{
    public readonly ConfigStore Store;
    public readonly FakeRunner Runner = new();
    public readonly List<LogEntry> Log = new();
    public ControllerEngine Engine = null!;
    /// <summary>Where the hand slider's movements go, if the test wants them.</summary>
    public ISliderOutput? Slider;

    public World()
    {
        Store = new ConfigStore(Path.Combine(Path.GetTempPath(), "kc-tests-" + Guid.NewGuid().ToString("N")));
        Store.Load();
    }

    public void Start()
    {
        Engine = new ControllerEngine(Store, Runner, new NullFeedback(), Slider);
        Engine.Logged += e => { lock (Log) Log.Add(e); };
    }

    public List<string> Triggers()
    {
        lock (Log) return Log.Where(e => e.Kind == LogKind.Trigger).Select(e => e.Text).ToList();
    }

    public GestureDef AddGesture(string name, IEnumerable<GestureExample> examples, Action<GestureDef>? configure = null)
    {
        var g = new GestureDef { Name = name };
        configure?.Invoke(g);
        Store.Config.Gestures.Add(g);
        Store.Data(g.Id).Examples.AddRange(examples);
        return g;
    }

    public Rule AddGestureRule(GestureDef g, string key, TargetDef? aimedAt = null)
    {
        var r = new Rule
        {
            Name = key, Trigger = TriggerKind.Gesture, GestureId = g.Id, TargetId = aimedAt?.Id,
            Actions = { new ActionDef { Kind = ActionKind.Keys, Keys = key } },
        };
        Store.Config.Rules.Add(r);
        return r;
    }

    public Rule AddPointRule(TargetDef t, ConfirmKind confirm, string key)
    {
        var r = new Rule
        {
            Name = key, Trigger = TriggerKind.Point, TargetId = t.Id, Confirm = confirm,
            Actions = { new ActionDef { Kind = ActionKind.Keys, Keys = key } },
        };
        Store.Config.Rules.Add(r);
        return r;
    }

    /// <summary>Registers a target the way a user would: by pointing at it from two different spots.</summary>
    public TargetDef AddTarget(string name, Vector3 position, int seed = 50)
    {
        var t = new TargetDef { Name = name };
        foreach (var (x, z) in new[] { (-0.6f, 2.2f), (0.7f, 3.0f) })
        {
            var stage = new Stage(seed++, x, z);
            var cap = new TargetCapture(0, new NullFeedback());
            stage.Hold(0.2).ForEach(f => cap.Push(f, f.Time));
            stage.MoveTo(stage.Body.OffsetOnSightLine(Hand.Right, position), SyntheticBody.RestLeft).ForEach(f => cap.Push(f, f.Time));
            stage.Hold(2.0).ForEach(f => cap.Push(f, f.Time));
            Assert.AreEqual(CapPhase.Done, cap.Phase, "pointing sample should have been captured");
            t.Samples.Add(cap.Result!);
        }
        Store.Config.Targets.Add(t);
        return t;
    }

    public void Feed(IEnumerable<BodyFrame> frames)
    {
        foreach (var f in frames) Engine.OnBodyFrame(f, f.Time);
    }

    public void Dispose()
    {
        try { Directory.Delete(Store.Folder, true); } catch (IOException) { }
    }
}

internal static class Audio
{
    public const int Rate = 16000;

    public static float[] Room(double seconds, Random rng, float level = 0.0015f)
    {
        var a = new float[(int)(seconds * Rate)];
        for (int i = 0; i < a.Length; i++) a[i] = (float)(rng.NextDouble() * 2 - 1) * level;
        return a;
    }

    /// <summary>A finger snap: a few milliseconds of bright, fast-decaying ringing.</summary>
    public static void AddSnap(float[] a, double at, float amp = 0.25f)
    {
        int start = (int)(at * Rate);
        for (int i = 0; i < 1200 && start + i < a.Length; i++)
        {
            double t = i / (double)Rate;
            double env = Math.Exp(-t / 0.004);
            a[start + i] += (float)(amp * env * (0.5 * Math.Sin(2 * Math.PI * 2600 * t) + 0.3 * Math.Sin(2 * Math.PI * 3700 * t + 1) + 0.2 * Math.Sin(2 * Math.PI * 5100 * t + 2)));
        }
    }

    /// <summary>A sound that starts abruptly and keeps going (a tone, a hiss, a held "sss").</summary>
    public static void AddSustained(float[] a, double at, double seconds, double hz, float amp = 0.2f)
    {
        int start = (int)(at * Rate), n = (int)(seconds * Rate);
        for (int i = 0; i < n && start + i < a.Length; i++) a[start + i] += (float)(amp * Math.Sin(2 * Math.PI * hz * i / Rate));
    }

    /// <summary>A dull thud: loud and short, but all low frequencies.</summary>
    public static void AddThump(float[] a, double at, float amp = 0.5f)
    {
        int start = (int)(at * Rate);
        for (int i = 0; i < 4000 && start + i < a.Length; i++)
        {
            double t = i / (double)Rate;
            a[start + i] += (float)(amp * Math.Exp(-t / 0.03) * Math.Sin(2 * Math.PI * 150 * t));
        }
    }
}
