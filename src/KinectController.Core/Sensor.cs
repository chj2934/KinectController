using System.Diagnostics;

namespace KinectController.Core;

/// <summary>How far a sensor has got, from "its software is not installed" to "delivering frames".</summary>
public enum SensorPresence
{
    /// <summary>The sensor's runtime is not installed (or could not be loaded).</summary>
    NoRuntime = 0,
    /// <summary>The runtime works, but no sensor is plugged in.</summary>
    Searching = 1,
    /// <summary>A sensor is plugged in but cannot be used yet (no power, not enough USB bandwidth...).</summary>
    Found = 2,
    /// <summary>Delivering frames.</summary>
    Ready = 3,
}

/// <summary>Where skeleton frames and microphone audio come from: a Kinect v2, a Kinect v1, or the built-in demo figure.</summary>
public interface ISensor : IDisposable
{
    SensorPresence Presence { get; }
    /// <summary>True while frames are arriving (Presence is Ready).</summary>
    bool Available { get; }
    string Status { get; }
    /// <summary>Sensor height above the floor in metres, or 0 if the floor is not in view.</summary>
    float SensorHeight { get; }
    /// <summary>Whether it can tell an open hand from a closed one (a Kinect v2 can, a Kinect v1 cannot).</summary>
    bool HandShapes { get; }
    event Action? StatusChanged;
    void Start();
}

public static class Clock
{
    /// <summary>Seconds on a monotonic clock shared by skeleton frames and audio.</summary>
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}

/// <summary>
/// Uses whichever Kinect is plugged in. The first sensor (the Kinect v2) wins when both are ready; the second
/// is told to stand aside through the <c>yield</c> callback it was built with.
/// </summary>
public sealed class SensorChooser : ISensor
{
    public const string NoRuntimeText =
        "No Kinect software found. Install the Kinect for Windows SDK 2.0 for a Kinect v2, or the Kinect for Windows SDK 1.8 for a Kinect v1 (Xbox 360).";
    public const string SearchingText = "Looking for a Kinect – check that it is plugged in and has power";

    private readonly ISensor _first, _second;

    public SensorChooser(ISensor first, ISensor second)
    {
        _first = first;
        _second = second;
        _first.StatusChanged += Raise;
        _second.StatusChanged += Raise;
    }

    /// <summary>The sensor whose state is shown: the one that got furthest, the first one on a tie.</summary>
    public ISensor Active => _second.Presence > _first.Presence ? _second : _first;

    public SensorPresence Presence => Active.Presence;
    public bool Available => Presence == SensorPresence.Ready;
    public float SensorHeight => Active.SensorHeight;
    public bool HandShapes => Active.HandShapes;
    public event Action? StatusChanged;

    public string Status => (_first.Presence, _second.Presence) switch
    {
        (SensorPresence.NoRuntime, SensorPresence.NoRuntime) => NoRuntimeText,
        (SensorPresence.Searching, SensorPresence.Searching) => SearchingText,
        _ => Active.Status,
    };

    private void Raise() => StatusChanged?.Invoke();

    public void Start()
    {
        _first.Start();
        _second.Start();
    }

    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
    }
}
