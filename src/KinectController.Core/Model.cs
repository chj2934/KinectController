using System.Numerics;
using System.Text.Json.Serialization;

namespace KinectController.Core;

public enum GestureKind { Motion, Pose }
public enum HandsMode { Auto, Right, Left, Both }
public enum RayModel { HeadHand, ShoulderHand, ElbowHand }
public enum TriggerKind { Gesture, Point }
public enum ConfirmKind { Snap, Dwell, Grip }
public enum ActionKind { Voicemeeter, Hue, Keys, Run, Http }
public enum HueCommand { Toggle, On, Off, Scene }
public enum SliderHand { Either, Right, Left }

public static class Ids
{
    public static string New() => Guid.NewGuid().ToString("N")[..10];
}

public sealed class GestureDef
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "New gesture";
    public GestureKind Kind { get; set; } = GestureKind.Motion;
    public HandsMode Hands { get; set; } = HandsMode.Auto;
    /// <summary>Also recognise the left/right mirrored version of the gesture.</summary>
    public bool Mirror { get; set; }
    /// <summary>Multiplier on the learned match threshold. Above 1 is more forgiving, below 1 stricter.</summary>
    public double Sensitivity { get; set; } = 1.0;
    /// <summary>How long a pose has to be held before it counts.</summary>
    public double HoldSeconds { get; set; } = 0.7;
    public bool Enabled { get; set; } = true;
}

/// <summary>A recorded demonstration: the raw (smoothed) skeleton, so features can be re-derived later.</summary>
public sealed class GestureExample
{
    public string Id { get; set; } = Ids.New();
    /// <summary>True for a "this is NOT the gesture" example, learned from a false trigger.</summary>
    public bool Negative { get; set; }
    public List<double> Times { get; set; } = new();
    /// <summary>Per frame: 25 joints x (x, y, z).</summary>
    public List<float[]> Joints { get; set; } = new();
    /// <summary>Per frame: right hand state, left hand state.</summary>
    public List<byte[]> Hands { get; set; } = new();
    /// <summary>
    /// Per frame: how well each of the 25 joints was tracked, one digit each (0 not tracked, 1 guessed, 2 tracked).
    /// Missing in recordings made before this was stored.
    /// </summary>
    public List<string>? Track { get; set; }

    [JsonIgnore] public int FrameCount => Joints.Count;
    [JsonIgnore] public double Duration => Times.Count > 1 ? Times[^1] - Times[0] : 0;

    public void Add(BodyFrame f)
    {
        Times.Add(Math.Round(f.Time, 4));
        var j = new float[BodyFrame.JointCount * 3];
        for (int i = 0; i < BodyFrame.JointCount; i++)
        {
            j[i * 3] = MathF.Round(f.Joints[i].X, 4);
            j[i * 3 + 1] = MathF.Round(f.Joints[i].Y, 4);
            j[i * 3 + 2] = MathF.Round(f.Joints[i].Z, 4);
        }
        Joints.Add(j);
        Hands.Add(new[] { (byte)f.RightHand, (byte)f.LeftHand });
        var track = new char[BodyFrame.JointCount];
        for (int i = 0; i < track.Length; i++) track[i] = (char)('0' + (int)f.Tracking[i]);
        (Track ??= new List<string>()).Add(new string(track));
    }

    /// <summary>Share of frames in which a joint was properly tracked, or null if this recording did not store that.</summary>
    public float? TrackedShare(JointId joint)
    {
        if (Track == null || Track.Count == 0) return null;
        int ok = 0;
        foreach (var t in Track) if ((int)joint < t.Length && t[(int)joint] == '2') ok++;
        return ok / (float)Track.Count;
    }

    public BodyFrame Frame(int i)
    {
        var f = new BodyFrame { Time = Times[i], RightHand = (HandPose)Hands[i][0], LeftHand = (HandPose)Hands[i][1] };
        var j = Joints[i];
        string? track = Track != null && i < Track.Count ? Track[i] : null;
        for (int k = 0; k < BodyFrame.JointCount; k++)
        {
            f.Joints[k] = new Vector3(j[k * 3], j[k * 3 + 1], j[k * 3 + 2]);
            f.Tracking[k] = track != null && k < track.Length ? (JointTracking)(track[k] - '0') : JointTracking.Tracked;
        }
        return f;
    }

    public static GestureExample From(IEnumerable<BodyFrame> frames, bool negative = false)
    {
        var e = new GestureExample { Negative = negative };
        foreach (var f in frames) e.Add(f);
        return e;
    }
}

public sealed class GestureData
{
    public List<GestureExample> Examples { get; set; } = new();
}

/// <summary>Averaged joint positions captured while the user pointed at a target and held still.</summary>
public sealed class PointSample
{
    public float[] Head { get; set; } = new float[3];
    public float[] Shoulder { get; set; } = new float[3];
    public float[] Elbow { get; set; } = new float[3];
    public float[] Hand { get; set; } = new float[3];

    public Ray ToRay(RayModel model)
    {
        var hand = V(Hand);
        var origin = model switch
        {
            RayModel.ShoulderHand => V(Shoulder),
            RayModel.ElbowHand => V(Elbow),
            _ => V(Head),
        };
        return new Ray(origin, Geo.SafeNormalize(hand - origin, Vector3.UnitZ));
    }

    private static Vector3 V(float[] a) => new(a[0], a[1], a[2]);
    public static float[] A(Vector3 v) => new[] { MathF.Round(v.X, 4), MathF.Round(v.Y, 4), MathF.Round(v.Z, 4) };
}

public sealed class TargetDef
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "New target";
    /// <summary>How far off (in degrees) a pointing ray may be and still count as pointing at this target.</summary>
    public double ToleranceDeg { get; set; } = 12;
    /// <summary>Distance used to place the target when there is only one pointing sample.</summary>
    public double AssumedDistance { get; set; } = 2.5;
    public List<PointSample> Samples { get; set; } = new();
}

public sealed class ActionDef
{
    public ActionKind Kind { get; set; }

    // Voicemeeter
    public string? Script { get; set; }
    /// <summary>The script in words, e.g. "Virtual inputs 1, 2, 3: A3 on", written when it was set up with the buttons.</summary>
    public string? Summary { get; set; }

    // Hue
    public HueCommand HueCommand { get; set; } = HueCommand.Toggle;
    /// <summary>"light", "grouped_light" or "scene".</summary>
    public string? HueType { get; set; }
    public string? HueId { get; set; }
    public string? HueName { get; set; }
    /// <summary>Optional brightness 1-100 applied when switching on.</summary>
    public int? Brightness { get; set; }

    // Keys
    public string? Keys { get; set; }

    // Run
    public string? Path { get; set; }
    public string? Args { get; set; }

    // Http
    public string? Url { get; set; }
    public string Method { get; set; } = "POST";
    public string? Headers { get; set; }
    public string? Body { get; set; }

    public string Describe() => Kind switch
    {
        ActionKind.Voicemeeter => "Voicemeeter: " + (string.IsNullOrWhiteSpace(Summary)
            ? Shorten((Script ?? "").Replace("\r", "").Replace("\n", " "), 60)
            : Shorten(Summary, 100)),
        ActionKind.Hue => HueCommand == HueCommand.Scene
            ? $"Hue: scene “{HueName}”"
            : $"Hue: {HueCommand.ToString().ToLowerInvariant()} “{HueName}”" + (Brightness is int b && HueCommand != HueCommand.Off ? $" at {b}%" : ""),
        ActionKind.Keys => "Press " + Keys,
        ActionKind.Run => "Run " + Shorten(System.IO.Path.GetFileName(Path ?? "") + " " + Args, 60),
        ActionKind.Http => $"{Method} {Shorten(Url ?? "", 60)}",
        _ => Kind.ToString(),
    };

    private static string Shorten(string s, int n) => s.Length <= n ? s.Trim() : s[..n].Trim() + "…";
}

public sealed class Rule
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "New rule";
    public bool Enabled { get; set; } = true;
    public TriggerKind Trigger { get; set; } = TriggerKind.Gesture;
    public string? GestureId { get; set; }
    /// <summary>Point trigger: the target pointed at. Gesture trigger: the target the gesture must be aimed at (null = any direction).</summary>
    public string? TargetId { get; set; }
    public ConfirmKind Confirm { get; set; } = ConfirmKind.Snap;
    public double CooldownSeconds { get; set; } = 1.0;
    public List<ActionDef> Actions { get; set; } = new();
}

public sealed class SnapSettings
{
    /// <summary>How far above the room's background level a sound must jump (dB).</summary>
    public double OnsetDb { get; set; } = 15;
    /// <summary>How far it must fall again within ~100 ms to count as a click rather than a sustained sound (dB).</summary>
    public double DecayDb { get; set; } = 10;
    /// <summary>Quietest peak that counts (dB re. full scale, high band).</summary>
    public double MinLevelDb { get; set; } = -52;
    /// <summary>Minimum share of the sound's energy that must sit above 2 kHz.</summary>
    public double MinHfRatio { get; set; } = 0.4;
}

public sealed class HueSettings
{
    public string? BridgeIp { get; set; }
    /// <summary>Application key, DPAPI-protected for the current Windows user.</summary>
    public string? AppKey { get; set; }
}

/// <summary>Something the hand slider turns up and down: Windows' volume, or a Voicemeeter strip or bus fader.</summary>
public sealed class VolumeChannel
{
    public const string Windows = "Windows";

    /// <summary>"Windows", or a Voicemeeter fader such as "Strip[5]" or "Bus[0]".</summary>
    public string Id { get; set; } = Windows;
    /// <summary>What to call it on screen, e.g. "Virtual input 1 (Voicemeeter Input)".</summary>
    public string? Name { get; set; }
}

/// <summary>
/// The hand slider: hold a hand out flat to take hold, then move it up and down for volume or sideways to move
/// through what is playing.
/// </summary>
public sealed class SliderSettings
{
    public bool Enabled { get; set; }
    /// <summary>Up and down changes the volume.</summary>
    public bool Volume { get; set; } = true;
    /// <summary>Left and right moves through the song or video.</summary>
    public bool Scrub { get; set; } = true;
    public SliderHand Hand { get; set; } = SliderHand.Either;
    /// <summary>How long the hand has to be held still to take hold.</summary>
    public double HoldSeconds { get; set; } = 0.5;
    /// <summary>How far the hand moves (cm) to go from silent to full volume.</summary>
    public double VolumeTravelCm { get; set; } = 40;
    /// <summary>How far 10 cm of sideways movement moves through a track, in seconds.</summary>
    public double ScrubSecondsPer10Cm { get; set; } = 15;
    /// <summary>What the slider turns up and down. Several move together, each from its own level.</summary>
    public List<VolumeChannel> Volumes { get; set; } = new() { new VolumeChannel() };
    /// <summary>Show the level in a small window on top of everything while the slider is held.</summary>
    public bool ShowOverlay { get; set; } = true;

    // Settings saved when only one thing could be chosen; read once into Volumes, never written again.
    [JsonInclude, JsonPropertyName("VolumeTarget")] internal string? OldTarget { get; set; }
    [JsonInclude, JsonPropertyName("VoicemeeterChannel")] internal string? OldChannel { get; set; }
    [JsonInclude, JsonPropertyName("VoicemeeterChannelName")] internal string? OldChannelName { get; set; }

    internal void Upgrade()
    {
        if (OldTarget == "Voicemeeter" && OldChannel != null) Volumes = new() { new VolumeChannel { Id = OldChannel, Name = OldChannelName } };
        OldTarget = OldChannel = OldChannelName = null;
    }
}

public sealed class Settings
{
    public bool StartArmed { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool FeedbackSounds { get; set; } = true;
    public bool LockSound { get; set; } = true;

    public RayModel PointingModel { get; set; } = RayModel.HeadHand;
    /// <summary>How close (degrees) a thrown/aimed gesture must be to a target to count as aimed at it.</summary>
    public double AimToleranceDeg { get; set; } = 30;
    public double LockDelayMs { get; set; } = 150;
    public double LockGraceMs { get; set; } = 500;
    public double DwellSeconds { get; set; } = 1.5;

    /// <summary>Kinect v1 only: use its seated mode, which tracks just the upper body (for sitting at a desk).</summary>
    public bool Kinect1Seated { get; set; }

    public int CountdownSeconds { get; set; } = 5;
    public int ExamplesPerSession { get; set; } = 5;

    public SnapSettings Snap { get; set; } = new();
    public HueSettings Hue { get; set; } = new();
    public SliderSettings Slider { get; set; } = new();
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public Settings Settings { get; set; } = new();
    public List<GestureDef> Gestures { get; set; } = new();
    public List<TargetDef> Targets { get; set; } = new();
    public List<Rule> Rules { get; set; } = new();
}
