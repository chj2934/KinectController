using System.IO;
using System.Numerics;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Sensors;
using KinectController.Core.Simulation;
using KinectController.Services;
using KinectController.Views;

namespace KinectController;

/// <summary>The app's long-lived services, shared by every screen.</summary>
public static class Hub
{
    private static System.Threading.Timer? _keepWarm;
    private static SliderOverlay? _overlay;

    public static ConfigStore Store { get; private set; } = null!;
    public static ControllerEngine Engine { get; private set; } = null!;
    public static ActionRunner Runner { get; private set; } = null!;
    /// <summary>Applies the hand slider: the volume, and moving through what is playing.</summary>
    public static MediaControl Media { get; private set; } = null!;
    /// <summary>What is playing, through Windows' media controls.</summary>
    public static IMediaPlayer Player { get; private set; } = null!;
    public static SoundFeedback Sounds { get; private set; } = null!;
    public static ISensor Sensor { get; private set; } = null!;
    public static bool Demo { get; private set; }

    public static AppConfig Config => Store.Config;

    /// <summary>Raised (on the calling thread) after the configuration was changed and saved.</summary>
    public static event Action? Changed;

    public static void Init(string folder, bool demo)
    {
        Demo = demo;
        Store = new ConfigStore(folder);
        Store.Load();
        if (demo && Store.Config.Gestures.Count == 0) DemoData.Seed(Store);
        if (demo) Store.Config.Settings.Slider.Enabled = true; // the demo figure shows the hand slider too

        Sounds = new SoundFeedback();
        Runner = new ActionRunner();
        ApplyHue();
        Player = new WindowsMediaPlayer();
        Media = new MediaControl(() => Config.Settings.Slider, VolumeFor, Player);
        Engine = new ControllerEngine(Store, Runner, Sounds, Media);
        if (demo) Engine.Armed = false; // the demo only shows what would happen; it never touches real devices
        Sensor = demo ? new DemoSensor(Engine) : CreateSensor();

        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Media.Report += (kind, text) => Engine.Log(kind, text);
        Media.Began += () => ui.BeginInvoke(() => (_overlay ??= new SliderOverlay()).Wake());

        // A Kinect v1 cannot see whether a hand is open or closed: re-learn gestures without that when one is in use.
        // Done on this (the UI) thread, which is the one that edits gestures, so the two never overlap.
        Sensor.StatusChanged += () => ui.BeginInvoke(() =>
        {
            if (Sensor.Available) Engine.HandShapesVisible = Sensor.HandShapes;
        });

        // Keep the encrypted connection to the Hue Bridge open so a gesture never waits for a handshake.
        _keepWarm = new System.Threading.Timer(_ => { if (!Demo) _ = Runner.Hue.WarmAsync(); }, null, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(4));
    }

    /// <summary>Whichever Kinect is plugged in: a v2 if there is one, otherwise a v1.</summary>
    private static ISensor CreateSensor()
    {
        var v2 = new KinectService(Engine);
        var v1 = new Kinect1Sensor(Engine, Kinect1Api.Load, standAside: () => v2.Available, seated: () => Config.Settings.Kinect1Seated);
        return new SensorChooser(v2, v1);
    }

    /// <summary>What the hand slider turns: Windows' volume and/or the Voicemeeter faders ticked on the Audio screen.</summary>
    public static IVolumeControl? VolumeFor(SliderSettings s) => VolumeGroup.For(s, Runner.Voicemeeter);

    /// <summary>True when the Kinect v1 software is installed, so its options are worth showing.</summary>
    public static bool Kinect1Installed => !Demo && (_kinect1Installed ??= Kinect1Api.FindAssembly() != null);
    private static bool? _kinect1Installed;

    public static void ApplyHue()
    {
        Runner.Hue.BridgeIp = Config.Settings.Hue.BridgeIp;
        Runner.Hue.AppKey = Secret.Unprotect(Config.Settings.Hue.AppKey);
    }

    /// <summary>Save the configuration and, if recognition is affected, re-learn gestures and re-place targets.</summary>
    public static void Apply(bool rebuild = true)
    {
        try
        {
            Store.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Engine.Log(LogKind.Error, "Could not save settings: " + e.Message);
        }
        if (rebuild) Engine.Rebuild();
        Changed?.Invoke();
    }

    public static void SaveGesture(string gestureId)
    {
        try
        {
            Store.SaveData(gestureId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Engine.Log(LogKind.Error, "Could not save the recording: " + e.Message);
        }
    }

    public static void Shutdown()
    {
        _keepWarm?.Dispose();
        Sensor?.Dispose();
        Media?.Dispose();
        Runner?.Dispose();
        Sounds?.Dispose();
    }
}

/// <summary>Sample gestures, targets and rules for demo mode, kept in their own folder away from the real configuration.</summary>
public static class DemoData
{
    public static readonly Vector3 Tv = new(1.6f, 0.1f, 0.4f);
    public static readonly Vector3 Lamp = new(-1.5f, -0.2f, 1.5f);
    public static readonly Vector3 Stand = new(0.2f, 0f, 2.6f);

    public static void Seed(ConfigStore store)
    {
        var cfg = store.Config;
        var rng = new Random(5);

        GestureDef AddGesture(string name, Func<Motion> motion)
        {
            var g = new GestureDef { Name = name };
            cfg.Gestures.Add(g);
            for (int i = 0; i < 5; i++)
            {
                var body = new SyntheticBody(20 + i) { Position = new Vector3((float)(rng.NextDouble() - 0.5), 0, 2.3f + (float)rng.NextDouble() * 0.6f) };
                var smoother = new BodySmoother();
                var m = motion().Vary(rng);
                var frames = new List<BodyFrame>();
                for (int k = -6; k <= (int)(m.Duration * 30) + 3; k++)
                {
                    m.Apply(body, Math.Clamp(k / 30.0, 0, m.Duration));
                    var f = body.Frame(k / 30.0 + 1);
                    smoother.Apply(f);
                    frames.Add(f);
                }
                store.Data(g.Id).Examples.Add(GestureExample.From(frames));
            }
            store.SaveData(g.Id);
            return g;
        }

        TargetDef AddTarget(string name, Vector3 position)
        {
            var t = new TargetDef { Name = name };
            foreach (var (x, z) in new[] { (-0.6f, 2.2f), (0.7f, 3.0f) })
            {
                var body = new SyntheticBody(1) { Position = new Vector3(x, 0, z), Noise = 0 };
                var hand = position.X > x ? Hand.Right : Hand.Left;
                if (hand == Hand.Right) body.RightHand = body.OffsetOnSightLine(hand, position);
                else body.LeftHand = body.OffsetOnSightLine(hand, position);
                var f = body.Frame(0);
                var arm = BodyFrame.Arm(hand);
                t.Samples.Add(new PointSample
                {
                    Head = PointSample.A(f[JointId.Head]), Shoulder = PointSample.A(f[arm.Shoulder]),
                    Elbow = PointSample.A(f[arm.Elbow]), Hand = PointSample.A(f[arm.Hand]),
                });
            }
            cfg.Targets.Add(t);
            return t;
        }

        var throwIt = AddGesture("Throw headphones", () => Motions.HeadphoneThrow());
        var wave = AddGesture("Wave", Motions.Wave);
        var tv = AddTarget("TV", Tv);
        var lamp = AddTarget("Lamp", Lamp);

        cfg.Rules.Add(new Rule
        {
            Name = "Sound to TV", Trigger = TriggerKind.Gesture, GestureId = throwIt.Id, TargetId = tv.Id,
            Actions = { new ActionDef { Kind = ActionKind.Voicemeeter, Script = "Strip[5].A1=0; Strip[5].A2=1" } },
        });
        cfg.Rules.Add(new Rule
        {
            Name = "Toggle lamp", Trigger = TriggerKind.Point, TargetId = lamp.Id, Confirm = ConfirmKind.Snap,
            Actions = { new ActionDef { Kind = ActionKind.Hue, HueCommand = HueCommand.Toggle, HueType = "light", HueId = "demo", HueName = "Lamp" } },
        });
        cfg.Rules.Add(new Rule
        {
            Name = "Play / pause", Trigger = TriggerKind.Gesture, GestureId = wave.Id,
            Actions = { new ActionDef { Kind = ActionKind.Keys, Keys = "MediaPlayPause" } },
        });
        store.Save();
    }
}
