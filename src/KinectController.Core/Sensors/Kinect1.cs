using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace KinectController.Core.Sensors;

/// <summary>The Kinect SDK 1.x KinectStatus values, same numbering.</summary>
public enum Kinect1Status
{
    Undefined = 0, Disconnected = 1, Connected = 2, Initializing = 3, Error = 4, NotPowered = 5, NotReady = 6,
    DeviceNotGenuine = 7, DeviceNotSupported = 8, InsufficientBandwidth = 9,
}

/// <summary>One tracked skeleton as a Kinect v1 reports it: 20 joints, in its own order, in camera space.</summary>
public sealed class Kinect1Body
{
    public const int JointCount = 20;
    public int TrackingId;
    public readonly Vector3[] Joints = new Vector3[JointCount];
    public readonly JointTracking[] Tracking = new JointTracking[JointCount];
}

/// <summary>One skeleton frame from a Kinect v1. Reused from frame to frame by the reader.</summary>
public sealed class Kinect1Frame
{
    private readonly List<Kinect1Body> _pool = new();
    private int _count;

    /// <summary>The floor plane (normal X, Y, Z and the sensor's height W); all zero when the floor is not in view.</summary>
    public Vector4 Floor;
    /// <summary>The SDK's own Skeleton[] that frames are copied into.</summary>
    internal Array? Raw;

    public int Count => _count;
    public Kinect1Body this[int i] => _pool[i];

    public void Clear() => _count = 0;

    public Kinect1Body Add()
    {
        if (_count == _pool.Count) _pool.Add(new Kinect1Body());
        return _pool[_count++];
    }
}

/// <summary>
/// Turns Kinect v1 skeletons into the app's 25-joint layout (the Kinect v2's), so everything downstream works the
/// same with either sensor.
/// </summary>
public static class Kinect1Layout
{
    /// <summary>Where each Kinect v1 joint (by its JointType number) goes. Only the spine and shoulder centre differ.</summary>
    public static readonly JointId[] ToJoint =
    {
        JointId.SpineBase, JointId.SpineMid, JointId.SpineShoulder, JointId.Head,
        JointId.ShoulderLeft, JointId.ElbowLeft, JointId.WristLeft, JointId.HandLeft,
        JointId.ShoulderRight, JointId.ElbowRight, JointId.WristRight, JointId.HandRight,
        JointId.HipLeft, JointId.KneeLeft, JointId.AnkleLeft, JointId.FootLeft,
        JointId.HipRight, JointId.KneeRight, JointId.AnkleRight, JointId.FootRight,
    };

    /// <summary>Kinect v1 JointType.ShoulderCenter: the one joint tracked in both its standing and seated modes.</summary>
    public const int ShoulderCenter = 2;

    public static BodyFrame ToBodyFrame(Kinect1Body body, WorldTransform world, double time)
    {
        var f = new BodyFrame { Time = time, TrackingId = (uint)body.TrackingId };
        for (int i = 0; i < Kinect1Body.JointCount; i++)
        {
            int j = (int)ToJoint[i];
            f.Joints[j] = world.ToWorld(body.Joints[i]);
            f.Tracking[j] = body.Tracking[i];
        }
        Complete(f);
        return f;
    }

    /// <summary>
    /// Fills in what a Kinect v1 does not report: the neck, thumbs and fingertips it does not have, and joints it
    /// lost track of (in seated mode, everything below the shoulders). Those are placed where they plausibly are,
    /// so drawings and distances stay sensible, but stay marked as not tracked: recognition never relies on them.
    /// </summary>
    public static void Complete(BodyFrame f)
    {
        var p = f.Joints;
        var t = f.Tracking;
        void Guess(JointId j, Vector3 at)
        {
            if (t[(int)j] == JointTracking.NotTracked) p[(int)j] = at;
        }
        Vector3 At(JointId j) => p[(int)j];

        var chest = At(JointId.SpineShoulder);
        var across = At(JointId.ShoulderRight) - At(JointId.ShoulderLeft);
        across.Y = 0;
        var right = Geo.SafeNormalize(across, Vector3.UnitX);
        var forward = Vector3.Cross(Vector3.UnitY, right);
        var down = -Vector3.UnitY;

        Guess(JointId.Head, chest - down * 0.22f);
        Guess(JointId.ShoulderRight, chest + right * 0.17f);
        Guess(JointId.ShoulderLeft, chest - right * 0.17f);
        foreach (var hand in new[] { Hand.Right, Hand.Left })
        {
            var arm = BodyFrame.Arm(hand);
            Guess(arm.Elbow, At(arm.Shoulder));
            Guess(arm.Wrist, At(arm.Elbow));
            Guess(arm.Hand, At(arm.Wrist));
        }

        Guess(JointId.SpineMid, chest + down * 0.25f);
        Guess(JointId.SpineBase, chest + down * 0.5f);
        var hips = At(JointId.SpineBase);
        Guess(JointId.HipRight, hips + right * 0.08f);
        Guess(JointId.HipLeft, hips - right * 0.08f);
        foreach (var (hip, knee, ankle, foot) in new[]
        {
            (JointId.HipRight, JointId.KneeRight, JointId.AnkleRight, JointId.FootRight),
            (JointId.HipLeft, JointId.KneeLeft, JointId.AnkleLeft, JointId.FootLeft),
        })
        {
            Guess(knee, At(hip) + down * 0.45f);
            Guess(ankle, At(knee) + down * 0.42f);
            Guess(foot, At(ankle) + forward * 0.1f);
        }

        // Joints only the Kinect v2 has. The neck is as certain as the two joints it is drawn between.
        p[(int)JointId.Neck] = Vector3.Lerp(chest, At(JointId.Head), 0.35f);
        t[(int)JointId.Neck] = (JointTracking)Math.Min((int)t[(int)JointId.Head], (int)t[(int)JointId.SpineShoulder]);
        foreach (var hand in new[] { Hand.Right, Hand.Left })
        {
            var arm = BodyFrame.Arm(hand);
            var along = Geo.SafeNormalize(At(arm.Hand) - At(arm.Wrist), Vector3.Zero);
            p[(int)arm.Tip] = At(arm.Hand) + along * 0.07f;
            t[(int)arm.Tip] = JointTracking.NotTracked;
            var thumb = hand == Hand.Right ? JointId.ThumbRight : JointId.ThumbLeft;
            p[(int)thumb] = At(arm.Hand);
            t[(int)thumb] = JointTracking.NotTracked;
        }
    }
}

/// <summary>The Kinect v1 software is not installed on this computer.</summary>
public sealed class Kinect1MissingException : Exception
{
    public Kinect1MissingException() : base("The Kinect for Windows SDK 1.8 is not installed.") { }
}

/// <summary>
/// The Kinect for Windows SDK 1.x (Microsoft.Kinect 1.8), reached through reflection. Its assembly has the same
/// name as the Kinect v2's, so it is loaded into a separate load context at run time, from wherever the SDK put
/// it; nothing of it is needed to build the app. Every member used is looked up once, up front, so a missing
/// or different SDK is reported straight away rather than on the first frame.
/// </summary>
public sealed class Kinect1Api
{
    public const string Namespace = "Microsoft.Kinect";
    private const int TrackedSkeleton = 2; // SkeletonTrackingState.Tracked

    private readonly PropertyInfo _sensors, _status, _skeletonStream, _trackingMode;
    private readonly MethodInfo _start, _stop, _enable, _openNextFrame;
    private readonly PropertyInfo _floor, _arrayLength;
    private readonly MethodInfo _copy, _frameDispose;
    private readonly Type _skeleton;
    private readonly PropertyInfo _skeletonState, _skeletonId, _joints, _jointAt, _jointPosition, _jointState, _x, _y, _z;
    private readonly object[][] _jointKeys = new object[Kinect1Body.JointCount][];
    private readonly object _standingMode, _seatedMode;
    private readonly MethodInfo? _accelerometer;
    private readonly PropertyInfo? _audioSource, _noiseSuppression, _gainControl, _echoMode;
    private readonly MethodInfo? _audioStart, _audioStop;
    private readonly object? _echoOff;

    /// <param name="sdk">Microsoft.Kinect 1.x, or (in tests) any assembly with the same types and members.</param>
    /// <param name="ns">The namespace those types live in.</param>
    public Kinect1Api(Assembly sdk, string ns = Namespace)
    {
        Type T(string name) => sdk.GetType(ns + "." + name) ?? throw Missing(name);
        Type? Maybe(string name) => sdk.GetType(ns + "." + name);
        const BindingFlags instance = BindingFlags.Public | BindingFlags.Instance;
        PropertyInfo P(Type t, string name, BindingFlags flags = instance) => t.GetProperty(name, flags) ?? throw Missing(t.Name + "." + name);
        MethodInfo M(Type t, string name, params Type[] args) => t.GetMethod(name, instance, args) ?? throw Missing(t.Name + "." + name);

        var sensor = T("KinectSensor");
        var stream = T("SkeletonStream");
        var frame = T("SkeletonFrame");
        _skeleton = T("Skeleton");
        var jointCollection = T("JointCollection");
        var joint = T("Joint");
        var point = T("SkeletonPoint");
        var jointType = T("JointType");
        var trackingMode = T("SkeletonTrackingMode");

        _sensors = P(sensor, "KinectSensors", BindingFlags.Public | BindingFlags.Static);
        _status = P(sensor, "Status");
        _skeletonStream = P(sensor, "SkeletonStream");
        _start = M(sensor, "Start");
        _stop = M(sensor, "Stop");
        _enable = M(stream, "Enable");
        _trackingMode = P(stream, "TrackingMode");
        _openNextFrame = M(stream, "OpenNextFrame", typeof(int));
        _floor = P(frame, "FloorClipPlane");
        _arrayLength = P(frame, "SkeletonArrayLength");
        _copy = M(frame, "CopySkeletonDataTo", _skeleton.MakeArrayType());
        _frameDispose = M(frame, "Dispose");
        _skeletonState = P(_skeleton, "TrackingState");
        _skeletonId = P(_skeleton, "TrackingId");
        _joints = P(_skeleton, "Joints");
        _jointAt = jointCollection.GetProperty("Item", instance, null, joint, new[] { jointType }, null) ?? throw Missing("JointCollection[JointType]");
        _jointPosition = P(joint, "Position");
        _jointState = P(joint, "TrackingState");
        _x = P(point, "X");
        _y = P(point, "Y");
        _z = P(point, "Z");
        for (int i = 0; i < Kinect1Body.JointCount; i++) _jointKeys[i] = new[] { Enum.ToObject(jointType, i) };
        _standingMode = Enum.ToObject(trackingMode, 0); // SkeletonTrackingMode.Default
        _seatedMode = Enum.ToObject(trackingMode, 1);   // SkeletonTrackingMode.Seated

        // Optional: levelling without a visible floor, and the microphones.
        _accelerometer = sensor.GetMethod("AccelerometerGetCurrentReading", instance, Type.EmptyTypes);
        _audioSource = sensor.GetProperty("AudioSource", instance);
        if (_audioSource != null)
        {
            var audio = _audioSource.PropertyType;
            _audioStart = audio.GetMethod("Start", instance, Type.EmptyTypes);
            _audioStop = audio.GetMethod("Stop", instance, Type.EmptyTypes);
            _noiseSuppression = audio.GetProperty("NoiseSuppression", instance);
            _gainControl = audio.GetProperty("AutomaticGainControlEnabled", instance);
            _echoMode = audio.GetProperty("EchoCancellationMode", instance);
            if (Maybe("EchoCancellationMode") is { IsEnum: true } echo) _echoOff = Enum.ToObject(echo, 0); // None
        }
    }

    public bool HasMicrophones => _audioStart != null;

    private static MissingMemberException Missing(string what) =>
        new($"This version of the Kinect v1 software is not supported (it has no {what}).");

    // ---- Loading ----

    /// <summary>Finds the installed Kinect v1 SDK and binds to it.</summary>
    /// <exception cref="Kinect1MissingException">It is not installed.</exception>
    public static Kinect1Api Load()
    {
        var path = FindAssembly() ?? throw new Kinect1MissingException();
        var context = new AssemblyLoadContext("Kinect v1");
        return new Kinect1Api(context.LoadFromAssemblyPath(path));
    }

    /// <summary>Where the Kinect v1 SDK's Microsoft.Kinect.dll is: the global assembly cache, else the SDK's folder.</summary>
    public static string? FindAssembly()
    {
        var found = new List<(Version Version, string Path)>();
        string gac = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "assembly");
        foreach (var arch in new[] { "GAC_MSIL", Environment.Is64BitProcess ? "GAC_64" : "GAC_32" })
        {
            var dir = Path.Combine(gac, arch, "Microsoft.Kinect");
            if (!Directory.Exists(dir)) continue;
            foreach (var d in Directory.GetDirectories(dir, "v4.0_1.*"))
            {
                // Folder names look like v4.0_1.8.0.0__31bf3856ad364e35.
                var name = Path.GetFileName(d);
                int end = name.IndexOf("__", StringComparison.Ordinal);
                var file = Path.Combine(d, "Microsoft.Kinect.dll");
                if (end > 5 && Version.TryParse(name[5..end], out var v) && File.Exists(file)) found.Add((v, file));
            }
        }

        var sdkRoots = new List<string>();
        if (Environment.GetEnvironmentVariable("KINECTSDK10_DIR") is { Length: > 0 } sdk) sdkRoots.Add(sdk);
        var kinectSdks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft SDKs", "Kinect");
        if (Directory.Exists(kinectSdks)) sdkRoots.AddRange(Directory.GetDirectories(kinectSdks, "v1.*"));
        foreach (var root in sdkRoots)
        {
            var file = Path.Combine(root, "Assemblies", "Microsoft.Kinect.dll");
            var name = Path.GetFileName(root.TrimEnd('\\', '/'));
            if (!File.Exists(file)) continue;
            // An SDK folder ranks below any copy in the assembly cache.
            found.Add((name.StartsWith('v') && Version.TryParse(name[1..], out var v) ? new Version(0, v.Major, v.Minor) : new Version(0, 0), file));
        }
        return found.Count == 0 ? null : found.MaxBy(f => f.Version).Path;
    }

    // ---- Sensors ----

    public List<(object Sensor, Kinect1Status Status)> Sensors()
    {
        var list = new List<(object, Kinect1Status)>();
        if (Get(_sensors, null) is IEnumerable all)
        {
            foreach (var s in all)
            {
                if (s != null) list.Add((s, StatusOf(s)));
            }
        }
        return list;
    }

    public Kinect1Status StatusOf(object sensor) => (Kinect1Status)Convert.ToInt32(Get(_status, sensor));

    /// <summary>Switches on skeleton tracking and starts the sensor.</summary>
    public void Open(object sensor, bool seated)
    {
        var stream = Get(_skeletonStream, sensor)!;
        Call(_enable, stream);
        SetSeated(sensor, seated);
        Call(_start, sensor);
    }

    public void SetSeated(object sensor, bool seated) => _trackingMode.SetValue(Get(_skeletonStream, sensor), seated ? _seatedMode : _standingMode);

    public void Close(object sensor) => Call(_stop, sensor);

    /// <summary>Waits up to <paramref name="waitMs"/> for the next skeleton frame and reads the tracked skeletons into <paramref name="into"/>.</summary>
    public bool ReadFrame(object sensor, int waitMs, Kinect1Frame into)
    {
        var frame = Call(_openNextFrame, Get(_skeletonStream, sensor), waitMs);
        if (frame == null) return false;
        try
        {
            into.Floor = Floor(Get(_floor, frame));
            int n = (int)Get(_arrayLength, frame)!;
            if (into.Raw == null || into.Raw.Length != n)
            {
                into.Raw = Array.CreateInstance(_skeleton, n);
                for (int i = 0; i < n; i++) into.Raw.SetValue(Activator.CreateInstance(_skeleton), i);
            }
            Call(_copy, frame, into.Raw);

            into.Clear();
            foreach (var s in into.Raw)
            {
                if (s == null || Convert.ToInt32(Get(_skeletonState, s)) != TrackedSkeleton) continue;
                var body = into.Add();
                body.TrackingId = Convert.ToInt32(Get(_skeletonId, s));
                var joints = Get(_joints, s)!;
                for (int i = 0; i < Kinect1Body.JointCount; i++)
                {
                    var joint = _jointAt.GetValue(joints, BindingFlags.DoNotWrapExceptions, null, _jointKeys[i], null)!;
                    var p = Get(_jointPosition, joint)!;
                    body.Joints[i] = new Vector3((float)Get(_x, p)!, (float)Get(_y, p)!, (float)Get(_z, p)!);
                    body.Tracking[i] = (JointTracking)Convert.ToInt32(Get(_jointState, joint));
                }
            }
            return true;
        }
        finally
        {
            Call(_frameDispose, frame);
        }
    }

    private static Vector4 Floor(object? plane)
    {
        if (plane is ITuple { Length: 4 } t && t[0] != null)
            return new Vector4(Convert.ToSingle(t[0]), Convert.ToSingle(t[1]), Convert.ToSingle(t[2]), Convert.ToSingle(t[3]));
        return Vector4.Zero;
    }

    /// <summary>Which way gravity pulls, from the sensor's accelerometer (sensor coordinates, in g), if it has one.</summary>
    public Vector3? Gravity(object sensor)
    {
        if (_accelerometer == null || Call(_accelerometer, sensor) is not { } reading) return null;
        var type = reading.GetType();
        float Axis(string name) => type.GetProperty(name)?.GetValue(reading) is float f ? f : float.NaN;
        var g = new Vector3(Axis("X"), Axis("Y"), Axis("Z"));
        return float.IsFinite(g.X + g.Y + g.Z) ? g : null;
    }

    // ---- Microphones ----

    /// <summary>
    /// Starts the microphone array: 16 kHz, 16-bit mono PCM. Echo cancellation, noise suppression and automatic
    /// gain are switched off, so a snap reaches the detector as sharp and at the same level as it was made.
    /// </summary>
    public Stream StartAudio(object sensor)
    {
        if (_audioSource == null || _audioStart == null) throw new NotSupportedException("this Kinect v1 software has no microphone access");
        var audio = Get(_audioSource, sensor) ?? throw new InvalidOperationException("the sensor reported no microphones");
        TrySet(_noiseSuppression, audio, false);
        TrySet(_gainControl, audio, false);
        if (_echoOff != null) TrySet(_echoMode, audio, _echoOff);
        return (Stream)Call(_audioStart, audio)!;
    }

    public void StopAudio(object sensor)
    {
        if (_audioSource == null || _audioStop == null) return;
        if (Get(_audioSource, sensor) is { } audio) Call(_audioStop, audio);
    }

    private static void TrySet(PropertyInfo? p, object target, object value)
    {
        if (p is not { CanWrite: true }) return;
        try
        {
            p.SetValue(target, value, BindingFlags.DoNotWrapExceptions, null, null, null);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or COMException or ArgumentException)
        {
            // A setting this sensor does not support: keep its default.
        }
    }

    // Exceptions thrown inside the SDK come out as themselves, not wrapped in TargetInvocationException.
    private static object? Get(PropertyInfo p, object? target) => p.GetValue(target, BindingFlags.DoNotWrapExceptions, null, null, null);

    private static object? Call(MethodInfo m, object? target, params object?[] args) =>
        m.Invoke(target, BindingFlags.DoNotWrapExceptions, null, args, null);
}

/// <summary>
/// Opens a Kinect v1 (Kinect for Xbox 360 or Kinect for Windows v1) and feeds the engine exactly as the Kinect v2
/// service does: levelled, smoothed body frames in the 25-joint layout, and microphone audio. Polls on its own
/// threads, finds the sensor when it is plugged in, and lets go of it when told another sensor is in use.
/// </summary>
public sealed class Kinect1Sensor : ISensor
{
    private const int FrameWaitMs = 100;

    private readonly ControllerEngine _engine;
    private readonly Func<Kinect1Api> _load;
    private readonly Func<bool> _standAside, _seated;
    private readonly WorldTransform _world = new();
    private readonly Kinect1Frame _frame = new();
    private readonly ManualResetEventSlim _wake = new();
    private BodySmoother _smoother = new();
    private Thread? _thread;
    private volatile bool _stopping;
    private volatile object? _device;
    private Kinect1Api? _api;
    private bool _seatedNow;
    private int _followed;
    private double _lastCheck, _lastGravity = double.NegativeInfinity, _lastFault = double.NegativeInfinity;

    public SensorPresence Presence { get; private set; } = SensorPresence.Searching;
    public bool Available => Presence == SensorPresence.Ready;
    public string Status { get; private set; } = "Looking for a Kinect v1…";
    public float SensorHeight => _world.SensorHeight;
    public bool HandShapes => false;
    public event Action? StatusChanged;

    /// <param name="load">Binds to the SDK; normally <see cref="Kinect1Api.Load"/>.</param>
    /// <param name="standAside">True while another sensor is in use: the Kinect v1 is then left alone.</param>
    /// <param name="seated">True to use the SDK's seated mode, which tracks the upper body only.</param>
    public Kinect1Sensor(ControllerEngine engine, Func<Kinect1Api> load, Func<bool>? standAside = null, Func<bool>? seated = null)
    {
        _engine = engine;
        _load = load;
        _standAside = standAside ?? (() => false);
        _seated = seated ?? (() => false);
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Kinect v1" };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            _api = _load();
        }
        catch (Kinect1MissingException)
        {
            SetStatus(SensorPresence.NoRuntime, "Kinect v1 software (SDK 1.8) is not installed");
            return;
        }
        catch (Exception e) when (e is FileLoadException or BadImageFormatException or MissingMemberException or IOException)
        {
            SetStatus(SensorPresence.NoRuntime, "Kinect v1 software problem: " + e.Message);
            return;
        }

        while (!_stopping)
        {
            try
            {
                if (_device == null) Connect();
                else Read(_device);
            }
            catch (Exception e) when (e is TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // The managed part of the SDK is there but its native part is not usable: nothing to retry.
                SetStatus(SensorPresence.NoRuntime, "Kinect v1 software problem: " + (e.InnerException ?? e).Message);
                break;
            }
            catch (Exception e) when (!_stopping)
            {
                // The SDK is reached through reflection, so any exception type can come out of it (an unplugged
                // sensor, a driver hiccup). This thread must outlive them all: report, let go and look again.
                ReportFault(e);
                CloseDevice();
                Pause(1000);
            }
        }
        CloseDevice();
    }

    private void Connect()
    {
        if (_standAside())
        {
            SetStatus(SensorPresence.Searching, StandAsideText);
            Pause(1000);
            return;
        }

        var sensors = _api!.Sensors();
        var usable = sensors.FirstOrDefault(s => s.Status == Kinect1Status.Connected).Sensor;
        if (usable == null)
        {
            var problem = sensors.Select(s => s.Status).FirstOrDefault(s => s is not (Kinect1Status.Disconnected or Kinect1Status.Undefined), Kinect1Status.Disconnected);
            SetStatus(problem == Kinect1Status.Disconnected ? SensorPresence.Searching : SensorPresence.Found, Describe(problem));
            Pause(1000);
            return;
        }

        _seatedNow = _seated();
        try
        {
            _api.Open(usable, _seatedNow);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // Typically: another program is using it.
            SetStatus(SensorPresence.Found, "Kinect v1 found, but it could not be started: " + e.Message);
            _api.Close(usable);
            Pause(2000);
            return;
        }
        _smoother = new BodySmoother();
        _followed = 0;
        _lastCheck = Clock.Now;
        _device = usable;
        SetStatus(SensorPresence.Ready, ConnectedText());
        if (_api.HasMicrophones) new Thread(() => ListenTo(usable)) { IsBackground = true, Name = "Kinect v1 audio" }.Start();
    }

    private const string StandAsideText = "Kinect v1 not in use: another Kinect is connected";

    private string ConnectedText() => _seatedNow ? "Kinect v1 connected (seated mode: upper body only)" : "Kinect v1 connected";

    public static string Describe(Kinect1Status status) => status switch
    {
        Kinect1Status.Connected => "Kinect v1 connected",
        Kinect1Status.Initializing => "Kinect v1 is starting up…",
        Kinect1Status.NotPowered => "Kinect v1 found, but it has no power – plug in its power adapter",
        Kinect1Status.InsufficientBandwidth => "Kinect v1 found, but its USB port is too busy – plug it straight into another port, not a hub",
        Kinect1Status.DeviceNotSupported => "This Kinect v1 is not supported by the installed software – a Kinect for Xbox 360 needs the full Kinect for Windows SDK 1.8, not just the runtime",
        Kinect1Status.DeviceNotGenuine => "This Kinect v1 is not recognised as a genuine sensor",
        Kinect1Status.NotReady or Kinect1Status.Error => "Kinect v1 found, but it is not ready – unplug it and plug it back in",
        _ => "Looking for a Kinect v1 – check that it is plugged in and has power",
    };

    private void Read(object device)
    {
        double now = Clock.Now;
        if (now - _lastCheck > 1)
        {
            // About once a second: still plugged in, still wanted, still in the right tracking mode?
            _lastCheck = now;
            if (_standAside())
            {
                CloseDevice();
                SetStatus(SensorPresence.Searching, StandAsideText);
                return;
            }
            if (_api!.StatusOf(device) != Kinect1Status.Connected)
            {
                CloseDevice();
                SetStatus(SensorPresence.Searching, "Kinect v1 disconnected");
                return;
            }
            if (_seated() != _seatedNow)
            {
                _seatedNow = !_seatedNow;
                _api.SetSeated(device, _seatedNow);
                SetStatus(SensorPresence.Ready, ConnectedText());
            }
        }
        if (_api!.ReadFrame(device, FrameWaitMs, _frame)) Deliver(_frame, device, Clock.Now);
    }

    /// <summary>Levels, converts and smooths one frame and hands it to the engine.</summary>
    internal void Deliver(Kinect1Frame frame, object? device, double now)
    {
        var floor = frame.Floor;
        if (new Vector3(floor.X, floor.Y, floor.Z).LengthSquared() > 0.25f)
        {
            _world.UpdateFloor(floor.X, floor.Y, floor.Z, floor.W);
        }
        else if (device != null && now - _lastGravity > 1)
        {
            // No floor in view: level against the accelerometer instead (gravity points down, so up is its opposite).
            _lastGravity = now;
            if (_api?.Gravity(device) is Vector3 g) _world.UpdateFloor(-g.X, -g.Y, -g.Z, 0);
        }

        // Keep following the same person while they stay in view; otherwise pick whoever is closest.
        Kinect1Body? followed = null, closest = null;
        float closestZ = float.MaxValue;
        for (int i = 0; i < frame.Count; i++)
        {
            var b = frame[i];
            if (b.TrackingId == _followed) followed = b;
            float z = b.Joints[Kinect1Layout.ShoulderCenter].Z;
            if (z > 0.3f && z < closestZ)
            {
                closestZ = z;
                closest = b;
            }
        }
        followed ??= closest;
        _followed = followed?.TrackingId ?? 0;

        BodyFrame? primary = null;
        List<BodyFrame>? others = null;
        for (int i = 0; i < frame.Count; i++)
        {
            var converted = Kinect1Layout.ToBodyFrame(frame[i], _world, now);
            if (ReferenceEquals(frame[i], followed))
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

    private void ListenTo(object device)
    {
        try
        {
            using var stream = _api!.StartAudio(device);
            var bytes = new byte[1024]; // 512 samples: 32 ms
            var samples = new float[bytes.Length / 2];
            int have = 0;
            while (!_stopping && ReferenceEquals(_device, device))
            {
                int n = stream.Read(bytes, have, bytes.Length - have);
                if (n <= 0) break;
                have += n;
                int count = have / 2;
                var pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(0, count * 2));
                for (int i = 0; i < count; i++) samples[i] = pcm[i] / 32768f;
                if (count > 0) _engine.OnAudio(samples.AsSpan(0, count), Clock.Now);
                if ((have & 1) == 1) bytes[0] = bytes[have - 1];
                have &= 1;
            }
        }
        catch (Exception e)
        {
            // Through reflection anything can come out of the SDK. While the sensor is in use, say why snaps
            // will not be heard; once it is being closed, the error is just the stream going away.
            if (!_stopping && ReferenceEquals(_device, device))
                _engine.Log(LogKind.Error, "The Kinect v1 microphones could not be used, so finger snaps will not be heard: " + e.Message);
        }
    }

    private void CloseDevice()
    {
        var device = _device;
        if (device == null || _api == null) return;
        _device = null;
        try
        {
            _api.StopAudio(device);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or COMException or ObjectDisposedException)
        {
            // going away anyway
        }
        try
        {
            _api.Close(device);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or COMException or ObjectDisposedException)
        {
            // going away anyway
        }
    }

    private void Pause(int ms) => _wake.Wait(ms);

    private void SetStatus(SensorPresence presence, string status)
    {
        if (presence == Presence && status == Status) return;
        Presence = presence;
        Status = status;
        StatusChanged?.Invoke();
    }

    private void ReportFault(Exception e)
    {
        if (Clock.Now - _lastFault < 10) return; // at most one report every ten seconds
        _lastFault = Clock.Now;
        _engine.Log(LogKind.Error, "Problem while reading the Kinect v1: " + e.Message);
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(2000);
    }
}
