using System.Numerics;
using System.Runtime.InteropServices;
using KinectController.Core;
using KinectController.Core.Simulation;
#if KINECT2
using K = Microsoft.Kinect;
#endif

namespace KinectController.Services;

#if KINECT2
/// <summary>
/// Opens the Kinect v2 and feeds the engine: body frames (levelled against gravity, the followed person's
/// joints smoothed) and the microphone array's audio. Kinect callbacks arrive on the SDK's own threads,
/// never the UI thread, so recognition is unaffected by anything the window is doing.
/// </summary>
public sealed class KinectService : ISensor
{
    private readonly ControllerEngine _engine;
    private readonly WorldTransform _world = new();
    private readonly BodySmoother _smoother = new();
    private readonly ManualResetEventSlim _stop = new();
    private K.KinectSensor? _sensor;
    private K.BodyFrameReader? _bodyReader;
    private K.AudioBeamFrameReader? _audioReader;
    private K.Body[] _bodies = Array.Empty<K.Body>();
    private byte[] _audio = Array.Empty<byte>();
    private ulong _followed;
    private double _lastFault = double.NegativeInfinity;

    public SensorPresence Presence { get; private set; } = SensorPresence.Searching;
    public bool Available => Presence == SensorPresence.Ready;
    public bool HandShapes => true;
    public string Status { get; private set; } = "Starting the Kinect…";
    public float SensorHeight => _world.SensorHeight;
    public event Action? StatusChanged;

    public KinectService(ControllerEngine engine)
    {
        _engine = engine;
    }

    public void Start()
    {
        // Subscribing from a plain thread (no UI synchronisation context) makes the SDK deliver frames on its own threads.
        new Thread(Run) { IsBackground = true, Name = "Kinect" }.Start();
    }

    private void Run()
    {
        try
        {
            _sensor = K.KinectSensor.GetDefault();
            _sensor.IsAvailableChanged += (_, e) => SetStatus(e.IsAvailable ? SensorPresence.Ready : SensorPresence.Searching,
                e.IsAvailable ? "Kinect v2 connected" : "Kinect v2 not detected – check its power and USB 3 cable");

            _bodies = new K.Body[_sensor.BodyFrameSource.BodyCount];
            _bodyReader = _sensor.BodyFrameSource.OpenReader();
            _bodyReader.FrameArrived += OnBodyFrame;

            _audio = new byte[_sensor.AudioSource.SubFrameLengthInBytes];
            _audioReader = _sensor.AudioSource.OpenReader();
            _audioReader.FrameArrived += OnAudioFrame;

            _sensor.Open();
            SetStatus(_sensor.IsAvailable ? SensorPresence.Ready : SensorPresence.Searching,
                _sensor.IsAvailable ? "Kinect v2 connected" : "Looking for the Kinect v2…");
            _stop.Wait();
        }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or BadImageFormatException or COMException or FileNotFoundException or TypeInitializationException)
        {
            SetStatus(SensorPresence.NoRuntime, "Kinect v2 software problem: " + (e.InnerException ?? e).Message);
        }
    }

    private void SetStatus(SensorPresence presence, string status)
    {
        Presence = presence;
        Status = status;
        StatusChanged?.Invoke();
    }

    private void OnBodyFrame(object? sender, K.BodyFrameArrivedEventArgs e)
    {
        // This runs on a Kinect SDK thread, where an escaped exception would end the process. One bad frame
        // must not do that, so this is the one place a catch-all is right: report it and carry on.
        try
        {
            HandleBodyFrame(e);
        }
        catch (Exception ex)
        {
            ReportFault(ex);
        }
    }

    private void ReportFault(Exception ex)
    {
        if (Clock.Now - _lastFault < 10) return; // at most one report every ten seconds
        _lastFault = Clock.Now;
        _engine.Log(LogKind.Error, "Problem while reading the Kinect: " + ex.Message);
    }

    private void HandleBodyFrame(K.BodyFrameArrivedEventArgs e)
    {
        double now = Clock.Now;
        using var frame = e.FrameReference.AcquireFrame();
        if (frame == null) return;

        var floor = frame.FloorClipPlane;
        _world.UpdateFloor(floor.X, floor.Y, floor.Z, floor.W);
        frame.GetAndRefreshBodyData(_bodies);

        // Keep following the same person while they stay in view; otherwise pick whoever is closest.
        K.Body? followed = null, closest = null;
        float closestZ = float.MaxValue;
        foreach (var b in _bodies)
        {
            if (b == null || !b.IsTracked) continue;
            if (b.TrackingId == _followed) followed = b;
            float z = b.Joints[K.JointType.SpineMid].Position.Z;
            if (z > 0.3f && z < closestZ) { closestZ = z; closest = b; }
        }
        followed ??= closest;
        _followed = followed?.TrackingId ?? 0;

        BodyFrame? primary = null;
        List<BodyFrame>? others = null;
        foreach (var b in _bodies)
        {
            if (b == null || !b.IsTracked) continue;
            var converted = Convert(b, now);
            if (ReferenceEquals(b, followed))
            {
                _smoother.Apply(converted);
                primary = converted;
            }
            else
            {
                (others ??= new List<BodyFrame>()).Add(converted);
            }
        }
        _engine.OnBodyFrame(primary, now, others);
    }

    private BodyFrame Convert(K.Body body, double now)
    {
        var f = new BodyFrame
        {
            Time = now, TrackingId = body.TrackingId,
            RightHand = (HandPose)(int)body.HandRightState, LeftHand = (HandPose)(int)body.HandLeftState,
        };
        foreach (var pair in body.Joints) // one dictionary per call, so fetch it once
        {
            int i = (int)pair.Key;
            if (i < 0 || i >= BodyFrame.JointCount) continue;
            var p = pair.Value.Position;
            f.Joints[i] = _world.ToWorld(new Vector3(p.X, p.Y, p.Z));
            f.Tracking[i] = (JointTracking)(int)pair.Value.TrackingState;
        }
        return f;
    }

    private void OnAudioFrame(object? sender, K.AudioBeamFrameArrivedEventArgs e)
    {
        try
        {
            HandleAudioFrame(e);
        }
        catch (Exception ex)
        {
            ReportFault(ex);
        }
    }

    private void HandleAudioFrame(K.AudioBeamFrameArrivedEventArgs e)
    {
        double now = Clock.Now;
        using var frames = e.FrameReference.AcquireBeamFrames();
        if (frames == null || frames.Count == 0) return;

        var subFrames = frames[0].SubFrames;
        var samples = MemoryMarshal.Cast<byte, float>(_audio.AsSpan());
        double subFrameSeconds = samples.Length / 16000.0;
        for (int i = 0; i < subFrames.Count; i++)
        {
            subFrames[i].CopyFrameDataToArray(_audio);
            _engine.OnAudio(samples, now - (subFrames.Count - 1 - i) * subFrameSeconds);
        }
    }

    public void Dispose()
    {
        _stop.Set();
        try
        {
            _bodyReader?.Dispose();
            _audioReader?.Dispose();
            _sensor?.Close();
        }
        catch (Exception e) when (e is InvalidOperationException or COMException)
        {
            // shutting down anyway
        }
    }
}
#else
/// <summary>Stands in for the Kinect v2 service when the app was built without the Kinect v2 SDK.</summary>
public sealed class KinectService : ISensor
{
    public KinectService(ControllerEngine engine)
    {
    }

    public SensorPresence Presence => SensorPresence.NoRuntime;
    public bool Available => false;
    public bool HandShapes => true;
    public string Status => "Kinect v2 support was not built in (the Kinect for Windows SDK 2.0 was not installed when this copy was built)";
    public float SensorHeight => 0;
    public event Action? StatusChanged { add { } remove { } }
    public void Start() { }
    public void Dispose() { }
}
#endif

/// <summary>
/// Demo mode: an animated figure that waves, throws and points, so the app can be explored (and its screens
/// checked) without standing in front of the sensor.
/// </summary>
public sealed class DemoSensor : ISensor
{
    private readonly ControllerEngine _engine;
    private readonly CancellationTokenSource _cts = new();

    public SensorPresence Presence => SensorPresence.Ready;
    public bool Available => true;
    public bool HandShapes => true;
    public string Status => "Demo mode – simulated person";
    public float SensorHeight => 1.0f;
    public event Action? StatusChanged;

    public DemoSensor(ControllerEngine engine)
    {
        _engine = engine;
    }

    public void Start()
    {
        new Thread(Run) { IsBackground = true, Name = "Demo sensor" }.Start();
        StatusChanged?.Invoke();
    }

    private void Run()
    {
        var body = new SyntheticBody(7) { Position = DemoData.Stand };
        var smoother = new BodySmoother();
        var rng = new Random(3);
        var quiet = new float[533];
        var snap = new float[533];
        for (int i = 0; i < 400; i++)
        {
            double t = i / 16000.0;
            snap[100 + i] = (float)(0.25 * Math.Exp(-t / 0.004) * (0.5 * Math.Sin(2 * Math.PI * 2600 * t) + 0.3 * Math.Sin(2 * Math.PI * 3700 * t + 1) + 0.2 * Math.Sin(2 * Math.PI * 5100 * t + 2)));
        }

        timeBeginPeriod(1); // so the simulated frames arrive at a steady 30 a second, like the real sensor's
        Motion? motion = null;
        double motionStart = Clock.Now + 1.5, snapAt = double.MaxValue, next = Clock.Now;
        int step = 0;
        float FaceTv() => MathF.Atan2(DemoData.Tv.X - body.Position.X, -(DemoData.Tv.Z - body.Position.Z));

        while (!_cts.IsCancellationRequested)
        {
            double now = Clock.Now;
            if (motion == null && now >= motionStart)
            {
                Vector3 r = body.RightHand, l = body.LeftHand;
                switch (step++ % 8)
                {
                    case 0: // take the headphones off and throw them at the TV
                        motion = Motions.HeadphoneThrow(body.OffsetToward(Hand.Right, DemoData.Tv)).Vary(rng, 0.1f, 0.02f);
                        break;
                    case 2: // hand out flat to take the slider, volume up, then down, and close the hand to let go
                        var flat = new Vector3(-0.08f, -0.12f, 0.33f);
                        Vector3 up = flat + new Vector3(0, 0.12f, 0), down = flat - new Vector3(0, 0.04f, 0);
                        motion = new Motion().Add(0, r, l).Add(0.6, flat, l).Add(1.7, flat, l).Add(2.5, up, l).Add(3.0, up, l)
                            .Add(3.9, down, l).Add(4.4, down, l).Add(4.7, down, l, HandPose.Closed);
                        break;
                    case 4:
                        motion = Motions.Wave().Vary(rng);
                        break;
                    case 6: // point at the lamp and snap
                        var aim = body.OffsetOnSightLine(Hand.Left, DemoData.Lamp);
                        motion = new Motion().Add(0, r, l).Add(0.6, r, aim).Add(2.8, r, aim);
                        snapAt = now + 1.6;
                        break;
                    default: // arms down, and turn to face wherever the next gesture is aimed
                        motion = new Motion().Add(0, r, l).Add(0.7, SyntheticBody.RestRight, SyntheticBody.RestLeft);
                        body.Yaw = step % 8 == 0 ? FaceTv() : 0f;
                        break;
                }
                motionStart = now;
            }
            if (motion != null)
            {
                motion.Apply(body, now - motionStart);
                if (now - motionStart > motion.Duration + 0.9)
                {
                    motion = null;
                    motionStart = now + 0.5;
                }
            }

            var f = body.Frame(now);
            smoother.Apply(f);
            if (now >= snapAt)
            {
                snapAt = double.MaxValue;
                _engine.OnAudio(snap, now);
            }
            else
            {
                _engine.OnAudio(quiet, now);
            }
            _engine.OnBodyFrame(f, now);

            next += 1.0 / 30;
            if (next < Clock.Now) next = Clock.Now;
            int wait = (int)((next - Clock.Now) * 1000);
            if (wait > 0) Thread.Sleep(wait);
        }
        timeEndPeriod(1);
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    public void Dispose() => _cts.Cancel();
}
