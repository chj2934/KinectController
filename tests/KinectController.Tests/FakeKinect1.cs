using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO.Pipes;

// A stand-in for the Kinect for Windows SDK 1.8 (Microsoft.Kinect 1.8.0.0) backed by a scripted device. The type
// and member names, signatures and enum values are the ones the real assembly's metadata lists; the app reaches
// the SDK through reflection, so this checks that binding, the frame reading and the audio path without a sensor.
namespace FakeKinect1;

public enum KinectStatus { Undefined, Disconnected, Connected, Initializing, Error, NotPowered, NotReady, DeviceNotGenuine, DeviceNotSupported, InsufficientBandwidth }

public enum JointType
{
    HipCenter, Spine, ShoulderCenter, Head, ShoulderLeft, ElbowLeft, WristLeft, HandLeft, ShoulderRight, ElbowRight, WristRight, HandRight,
    HipLeft, KneeLeft, AnkleLeft, FootLeft, HipRight, KneeRight, AnkleRight, FootRight,
}

public enum JointTrackingState { NotTracked, Inferred, Tracked }

public enum SkeletonTrackingState { NotTracked, PositionOnly, Tracked }

public enum SkeletonTrackingMode { Default, Seated }

public enum EchoCancellationMode { None, CancellationOnly, CancellationAndSuppression }

public struct SkeletonPoint
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
}

public struct Vector4
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float W { get; set; }
}

public struct Joint
{
    public SkeletonPoint Position { get; set; }
    public JointType JointType { get; internal set; }
    public JointTrackingState TrackingState { get; set; }
}

public sealed class JointCollection : IEnumerable
{
    private readonly Joint[] _joints = new Joint[20];

    public JointCollection()
    {
        for (int i = 0; i < _joints.Length; i++) _joints[i].JointType = (JointType)i;
    }

    public int Count => _joints.Length;

    public Joint this[JointType type]
    {
        get => _joints[(int)type];
        set => _joints[(int)type] = value;
    }

    public IEnumerator GetEnumerator() => _joints.GetEnumerator();
}

public sealed class Skeleton
{
    public SkeletonTrackingState TrackingState { get; set; }
    public int TrackingId { get; set; }
    public SkeletonPoint Position { get; set; }
    public JointCollection Joints { get; private set; } = new();
}

public sealed class SkeletonFrame : IDisposable
{
    internal readonly Skeleton[] Data = Enumerable.Range(0, 6).Select(_ => new Skeleton()).ToArray();

    public long Timestamp { get; set; }
    public int FrameNumber { get; set; }
    public Tuple<float, float, float, float> FloorClipPlane { get; set; } = Tuple.Create(0f, 0f, 0f, 0f);
    public int SkeletonArrayLength => Data.Length;
    public bool Disposed { get; private set; }

    public void CopySkeletonDataTo(Skeleton[] skeletonData)
    {
        if (skeletonData.Length != Data.Length) throw new ArgumentException("wrong length", nameof(skeletonData));
        for (int i = 0; i < Data.Length; i++)
        {
            var into = skeletonData[i] ??= new Skeleton();
            into.TrackingState = Data[i].TrackingState;
            into.TrackingId = Data[i].TrackingId;
            into.Position = Data[i].Position;
            for (int j = 0; j < 20; j++) into.Joints[(JointType)j] = Data[i].Joints[(JointType)j];
        }
    }

    public void Dispose() => Disposed = true;
}

public sealed class SkeletonStream
{
    internal readonly BlockingCollection<SkeletonFrame> Pending = new();

    public bool IsEnabled { get; private set; }
    public SkeletonTrackingMode TrackingMode { get; set; }
    public int FramesTaken;

    public void Enable() => IsEnabled = true;

    public void Disable() => IsEnabled = false;

    public SkeletonFrame OpenNextFrame(int millisecondsWait)
    {
        if (!IsEnabled) throw new InvalidOperationException("skeleton stream not enabled");
        if (!Pending.TryTake(out var frame, millisecondsWait)) return null!;
        Interlocked.Increment(ref FramesTaken);
        return frame;
    }
}

public sealed class KinectAudioSource
{
    private AnonymousPipeServerStream? _speaker;

    public bool NoiseSuppression { get; set; } = true;
    public bool AutomaticGainControlEnabled { get; set; } = true;
    public EchoCancellationMode EchoCancellationMode { get; set; } = EchoCancellationMode.CancellationOnly;
    public bool Started => _speaker != null;

    /// <summary>The microphones' stream: whatever the test plays into it, as 16-bit PCM.</summary>
    public Stream Start()
    {
        _speaker = new AnonymousPipeServerStream(PipeDirection.Out);
        return new AnonymousPipeClientStream(PipeDirection.In, _speaker.ClientSafePipeHandle);
    }

    public void Stop()
    {
        _speaker?.Dispose();
        _speaker = null;
    }

    internal void Play(float[] samples)
    {
        var pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Clamp(samples[i] * 32768f, short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)s;
            pcm[2 * i + 1] = (byte)(s >> 8);
        }
        _speaker!.Write(pcm);
        _speaker.Flush();
    }
}

public sealed class KinectSensorCollection : ReadOnlyCollection<KinectSensor>
{
    internal KinectSensorCollection() : base(new List<KinectSensor>()) { }

    internal void Set(params KinectSensor[] sensors)
    {
        Items.Clear();
        foreach (var s in sensors) Items.Add(s);
    }
}

public sealed class KinectSensor
{
    public static KinectSensorCollection KinectSensors { get; } = new();

    public KinectStatus Status { get; internal set; } = KinectStatus.Connected;
    public SkeletonStream SkeletonStream { get; } = new();
    public KinectAudioSource AudioSource { get; } = new();
    public bool IsRunning { get; private set; }
    internal Vector4 Gravity = new() { Y = -1 };

    public void Start() => IsRunning = true;

    public void Stop()
    {
        IsRunning = false;
        AudioSource.Stop();
    }

    public Vector4 AccelerometerGetCurrentReading() => Gravity;
}
