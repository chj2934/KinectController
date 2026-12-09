using System.Numerics;
using KinectController.Core;
using KinectController.Core.Recognition;
using KinectController.Core.Sensors;
using KinectController.Core.Simulation;
using V1 = FakeKinect1;

namespace KinectController.Tests;

/// <summary>The Kinect v1 path, driven through a stand-in for its SDK (see FakeKinect1.cs).</summary>
[TestClass]
public class Kinect1Tests
{
    private static readonly V1.JointType[] UpperBody =
    {
        V1.JointType.Head, V1.JointType.ShoulderCenter, V1.JointType.ShoulderLeft, V1.JointType.ShoulderRight, V1.JointType.ElbowLeft,
        V1.JointType.ElbowRight, V1.JointType.WristLeft, V1.JointType.WristRight, V1.JointType.HandLeft, V1.JointType.HandRight,
    };

    private static Kinect1Api FakeApi() => new(typeof(V1.KinectSensor).Assembly, "FakeKinect1");

    /// <summary>The app's joint at the same place on the body as a Kinect v1 joint (only the spine's names differ).</summary>
    private static JointId Same(V1.JointType t) => t switch
    {
        V1.JointType.HipCenter => JointId.SpineBase,
        V1.JointType.Spine => JointId.SpineMid,
        V1.JointType.ShoulderCenter => JointId.SpineShoulder,
        _ => Enum.Parse<JointId>(t.ToString()),
    };

    /// <summary>
    /// What a Kinect v1 pitched by <paramref name="pitchDeg"/> reports for these bodies. Seated mode reports only
    /// the ten upper-body joints; the rest come back untracked at (0, 0, 0), as the SDK does.
    /// </summary>
    private static V1.SkeletonFrame Capture(IReadOnlyList<BodyFrame> bodies, float pitchDeg, bool seated = false, float height = 0.8f)
    {
        var toCamera = Matrix4x4.CreateRotationX(pitchDeg * MathF.PI / 180);
        var up = Vector3.TransformNormal(Vector3.UnitY, toCamera);
        var frame = new V1.SkeletonFrame { FloorClipPlane = Tuple.Create(up.X, up.Y, up.Z, height) };

        // Someone the SDK only knows the position of: must be ignored.
        frame.Data[0].TrackingState = V1.SkeletonTrackingState.PositionOnly;
        frame.Data[0].TrackingId = 5;

        for (int k = 0; k < bodies.Count; k++)
        {
            var s = frame.Data[1 + 3 * k];
            s.TrackingState = V1.SkeletonTrackingState.Tracked;
            s.TrackingId = 70 + k;
            foreach (var t in Enum.GetValues<V1.JointType>())
            {
                bool lost = seated && !UpperBody.Contains(t);
                var p = lost ? Vector3.Zero : Vector3.Transform(bodies[k][Same(t)], toCamera);
                s.Joints[t] = new V1.Joint
                {
                    Position = new V1.SkeletonPoint { X = p.X, Y = p.Y, Z = p.Z },
                    TrackingState = lost ? V1.JointTrackingState.NotTracked : (V1.JointTrackingState)(int)bodies[k].State(Same(t)),
                };
            }
        }
        return frame;
    }

    [TestMethod]
    public void Kinect1SkeletonsArriveLevelledInTheAppsJointLayout()
    {
        var api = FakeApi();
        var device = new V1.KinectSensor();
        api.Open(device, seated: false);
        Assert.IsTrue(device.IsRunning && device.SkeletonStream.IsEnabled, "opening starts the sensor with skeleton tracking on");

        var frame = new Kinect1Frame();
        Assert.IsFalse(api.ReadFrame(device, 10, frame), "no frame yet");

        var near = new SyntheticBody(3) { Position = new Vector3(0.4f, 0, 2.2f) }.Frame(0);
        var far = new SyntheticBody(4) { Position = new Vector3(-0.5f, 0, 3.1f), Yaw = 0.4f }.Frame(0);
        var sent = Capture(new[] { near, far }, pitchDeg: 12);
        device.SkeletonStream.Pending.Add(sent);
        Assert.IsTrue(api.ReadFrame(device, 100, frame));
        Assert.IsTrue(sent.Disposed, "every frame is handed back to the SDK");
        Assert.AreEqual(2, frame.Count, "the two fully tracked people, not the position-only one");

        var world = new WorldTransform();
        world.UpdateFloor(frame.Floor.X, frame.Floor.Y, frame.Floor.Z, frame.Floor.W);
        Assert.AreEqual(0.8f, world.SensorHeight, 1e-4f);

        var f = Kinect1Layout.ToBodyFrame(frame[0], world, 5.0);
        Assert.AreEqual(70ul, f.TrackingId);
        Assert.AreEqual(5.0, f.Time);
        foreach (var t in Enum.GetValues<V1.JointType>())
        {
            var j = Same(t);
            Assert.IsTrue(Vector3.Distance(near[j], f[j]) < 1e-4f, $"{t} should land on {j}, levelled: {near[j]} vs {f[j]}");
            Assert.AreEqual(near.State(j), f.State(j), $"{j} tracking state");
        }

        // What a Kinect v1 does not have.
        Assert.AreEqual(JointTracking.Tracked, f.State(JointId.Neck), "the neck is as sure as the head and chest it sits between");
        Assert.IsTrue(f[JointId.Neck].Y > f[JointId.SpineShoulder].Y && f[JointId.Neck].Y < f[JointId.Head].Y);
        foreach (var j in new[] { JointId.HandTipRight, JointId.HandTipLeft, JointId.ThumbRight, JointId.ThumbLeft })
        {
            Assert.AreEqual(JointTracking.NotTracked, f.State(j), $"{j} is never claimed as seen");
            Assert.IsTrue(Vector3.Distance(f[j], f[j is JointId.HandTipRight or JointId.ThumbRight ? JointId.HandRight : JointId.HandLeft]) < 0.1f);
        }
        Assert.AreEqual(HandPose.Unknown, f.RightHand, "a Kinect v1 cannot tell an open hand from a closed one");

        var second = Kinect1Layout.ToBodyFrame(frame[1], world, 5.0);
        Assert.IsTrue(Vector3.Distance(far[JointId.HandLeft], second[JointId.HandLeft]) < 1e-4f);
    }

    [TestMethod]
    public void SeatedModeFillsInTheHiddenBodyWithoutClaimingToSeeIt()
    {
        var api = FakeApi();
        var device = new V1.KinectSensor();
        api.Open(device, seated: true);
        Assert.AreEqual(V1.SkeletonTrackingMode.Seated, device.SkeletonStream.TrackingMode);

        var body = new SyntheticBody(5) { Position = new Vector3(0.1f, 0, 2.0f) }.Frame(0);
        device.SkeletonStream.Pending.Add(Capture(new[] { body }, pitchDeg: -8, seated: true));
        var frame = new Kinect1Frame();
        Assert.IsTrue(api.ReadFrame(device, 100, frame));
        var world = new WorldTransform();
        world.UpdateFloor(frame.Floor.X, frame.Floor.Y, frame.Floor.Z, frame.Floor.W);
        var f = Kinect1Layout.ToBodyFrame(frame[0], world, 0);

        foreach (var t in UpperBody) Assert.IsTrue(Vector3.Distance(body[Same(t)], f[Same(t)]) < 1e-4f, $"{t} is reported as seen");
        var chest = f[JointId.SpineShoulder];
        foreach (var t in Enum.GetValues<V1.JointType>().Except(UpperBody))
        {
            var j = Same(t);
            Assert.AreEqual(JointTracking.NotTracked, f.State(j), $"{j} was not seen, so it must not be trusted");
            Assert.IsTrue(f[j].Y < chest.Y - 0.2f, $"{j} is placed below the chest, not at the sensor: {f[j]}");
            Assert.IsTrue(MathF.Abs(f[j].Z - chest.Z) < 0.3f && MathF.Abs(f[j].X - chest.X) < 0.3f, $"{j} stays under the person: {f[j]} vs chest {chest}");
        }
        Assert.IsTrue(f[JointId.AnkleRight].Y < f[JointId.KneeRight].Y && f[JointId.KneeRight].Y < f[JointId.HipRight].Y);
    }

    [TestMethod]
    public void GesturesWorkOnAKinectV1StandingAndSeated()
    {
        using var w = new World();
        // Taught from Kinect v2-style recordings...
        var thr = w.AddGesture("throw", RecognitionTests.Demos(() => Motions.HeadphoneThrow(), 5, 100));
        var wave = w.AddGesture("wave", RecognitionTests.Demos(Motions.Wave, 5, 200));
        // ...and one recorded on a Kinect v1 in seated mode.
        var push = w.AddGesture("push", RecordSeatedOnKinect1(Motions.PushForward, 5, 300));
        w.AddGestureRule(thr, "THROW");
        w.AddGestureRule(wave, "WAVE");
        w.AddGestureRule(push, "PUSH");
        w.Start();

        // The throw was taught with the hands closing on the headphones and opening to let go. A Kinect v1 cannot
        // see that, so once one is in use (the app sets this when it connects) the gestures are re-learnt without it.
        Assert.IsTrue(w.Engine.Models.Single(m => m.Def.Id == thr.Id).UsesGrip, "precondition: taught with hand shapes");
        w.Engine.HandShapesVisible = false;
        Assert.IsFalse(w.Engine.Models.Any(m => m.UsesGrip), "nothing may depend on what a Kinect v1 cannot see");

        var pushModel = w.Engine.Models.Single(m => m.Def.Id == push.Id);
        Console.WriteLine($"push recorded seated on a v1: {pushModel.FocusText}, threshold {pushModel.Threshold:F3}");
        CollectionAssert.DoesNotContain(pushModel.Focus, BodyPart.RightLeg, "legs the sensor never saw are not part of it");
        CollectionAssert.DoesNotContain(pushModel.Focus, BodyPart.LeftLeg);
        CollectionAssert.DoesNotContain(pushModel.Focus, BodyPart.Torso);

        var api = FakeApi();
        var device = new V1.KinectSensor();
        api.Open(device, seated: false);
        var v1 = new Kinect1Sensor(w.Engine, () => api);
        var frame = new Kinect1Frame();
        void Feed(IEnumerable<BodyFrame> frames, bool seated)
        {
            foreach (var f in frames)
            {
                device.SkeletonStream.Pending.Add(Capture(new[] { f }, pitchDeg: 10, seated: seated));
                Assert.IsTrue(api.ReadFrame(device, 0, frame));
                v1.Deliver(frame, null, f.Time);
            }
        }

        var rng = new Random(7);
        double t = 0;
        var expected = new List<string>();
        foreach (bool seated in new[] { false, true })
        {
            var s = new Stage(900 + expected.Count, 0.3f, 2.6f, 0.15f, startTime: t) { Smooth = false };
            Feed(s.Hold(1.0), seated);
            Assert.IsNotNull(w.Engine.Live.Body, "the person is followed");
            foreach (var fidget in Motions.Fidgets())
            {
                Feed(s.Perform(fidget.Vary(rng)), seated);
                Feed(s.Hold(0.5), seated);
            }
            Assert.AreEqual(expected.Count, w.Triggers().Count, $"everyday movement (seated: {seated}) must not trigger: " + string.Join(" | ", w.Triggers()));

            foreach (var (motion, key) in new[] { (Motions.HeadphoneThrow(), "THROW"), (Motions.Wave(), "WAVE"), (Motions.PushForward(), "PUSH") })
            {
                Feed(s.Perform(motion.Vary(rng), 0.6), seated);
                Feed(s.Rest(), seated);
                Feed(s.Hold(0.6), seated);
                expected.Add(key);
                Assert.AreEqual(expected.Count, w.Triggers().Count, $"{key} (seated: {seated}): " + string.Join(" | ", w.Triggers()));
                StringAssert.Contains(w.Triggers()[^1], key);
            }
            t = s.T + 1;
        }
    }

    /// <summary>Demonstrations as the app would record them from a Kinect v1 in seated mode.</summary>
    private static List<GestureExample> RecordSeatedOnKinect1(Func<Motion> motion, int count, int seed)
    {
        var rng = new Random(seed);
        var api = FakeApi();
        var device = new V1.KinectSensor();
        api.Open(device, seated: true);
        var frame = new Kinect1Frame();
        var list = new List<GestureExample>();
        for (int i = 0; i < count; i++)
        {
            var stage = new Stage(seed + i, (float)(rng.NextDouble() - 0.5), 2.0f + (float)rng.NextDouble() * 0.6f, (float)(rng.NextDouble() - 0.5) * 0.5f) { Smooth = false };
            var raw = stage.Hold(0.2);
            raw.AddRange(stage.Perform(motion().Vary(rng), 0.1));
            var world = new WorldTransform();
            var smoother = new BodySmoother();
            var frames = new List<BodyFrame>();
            foreach (var r in raw)
            {
                device.SkeletonStream.Pending.Add(Capture(new[] { r }, pitchDeg: -5, seated: true));
                Assert.IsTrue(api.ReadFrame(device, 0, frame));
                world.UpdateFloor(frame.Floor.X, frame.Floor.Y, frame.Floor.Z, frame.Floor.W);
                var f = Kinect1Layout.ToBodyFrame(frame[0], world, r.Time);
                smoother.Apply(f);
                frames.Add(f);
            }
            list.Add(GestureExample.From(frames));
        }
        return list;
    }

    [TestMethod]
    public void FindsTheKinectV1FeedsFramesAndSoundAndLetsGoWhenAsked()
    {
        static void WaitFor(Func<bool> condition, string what, int ms = 4000) =>
            Assert.IsTrue(SpinWait.SpinUntil(condition, ms), "timed out waiting for: " + what);

        using var w = new World();
        w.Start();
        var device = new V1.KinectSensor { Status = V1.KinectStatus.NotPowered };
        V1.KinectSensor.KinectSensors.Set(device);
        try
        {
            bool seated = false, standAside = false;
            using var v1 = new Kinect1Sensor(w.Engine, FakeApi, () => standAside, () => seated);
            v1.Start();
            WaitFor(() => v1.Presence == SensorPresence.Found, "the unpowered sensor to be noticed");
            StringAssert.Contains(v1.Status, "power adapter");
            Assert.IsFalse(device.IsRunning);

            device.Status = V1.KinectStatus.Connected;
            WaitFor(() => v1.Available && device.IsRunning, "the sensor to be opened");
            Assert.AreEqual(V1.SkeletonTrackingMode.Default, device.SkeletonStream.TrackingMode);

            var body = new SyntheticBody(4) { Position = new Vector3(0, 0, 2.5f) };
            for (int i = 0; i < 15; i++) device.SkeletonStream.Pending.Add(Capture(new[] { body.Frame(i / 30.0) }, 0));
            WaitFor(() => w.Engine.Live.Body != null, "frames to reach the engine");
            Assert.AreEqual(0.8f, v1.SensorHeight, 0.01f);

            WaitFor(() => device.AudioSource.Started, "the microphones to start");
            Assert.IsFalse(device.AudioSource.NoiseSuppression, "noise suppression would blunt snaps");
            Assert.IsFalse(device.AudioSource.AutomaticGainControlEnabled, "automatic gain would make snap levels drift");
            Assert.AreEqual(V1.EchoCancellationMode.None, device.AudioSource.EchoCancellationMode);
            w.Engine.StartSnapCalibration();
            var sound = Audio.Room(2.0, new Random(1));
            Audio.AddSnap(sound, 1.4);
            device.AudioSource.Play(sound);
            WaitFor(() => w.Engine.SnapCalibration is { Count: > 0 }, "a snap heard through the Kinect v1 microphones");
            Assert.AreEqual(1, w.Engine.StopSnapCalibration().Count, "one snap, heard once");

            seated = true;
            WaitFor(() => device.SkeletonStream.TrackingMode == V1.SkeletonTrackingMode.Seated, "seated mode to be switched on");
            WaitFor(() => v1.Status.Contains("seated"), "the status to say so");

            standAside = true;
            WaitFor(() => !device.IsRunning && !v1.Available, "the Kinect v1 to be let go while another Kinect is in use");
            StringAssert.Contains(v1.Status, "another Kinect");
            Assert.IsFalse(device.AudioSource.Started, "its microphones are released too");

            standAside = false;
            WaitFor(() => device.IsRunning && v1.Available, "the Kinect v1 to be picked up again");
            v1.Dispose();
            Assert.IsFalse(device.IsRunning, "closing the app stops the sensor");
            lock (w.Log) Assert.IsFalse(w.Log.Any(e => e.Kind == LogKind.Error), string.Join(" | ", w.Log.Select(e => e.Text)));
        }
        finally
        {
            V1.KinectSensor.KinectSensors.Set();
        }
    }

    [TestMethod]
    public void MissingOrUnusableKinect1SoftwareIsReportedNotThrown()
    {
        using var w = new World();
        w.Start();

        using var missing = new Kinect1Sensor(w.Engine, () => throw new Kinect1MissingException());
        missing.Start();
        Assert.IsTrue(SpinWait.SpinUntil(() => missing.Presence == SensorPresence.NoRuntime, 2000));
        StringAssert.Contains(missing.Status, "not installed");

        // A different SDK (here: an assembly without the Kinect types) is refused up front with a clear reason.
        var ex = Assert.ThrowsException<MissingMemberException>(() => new Kinect1Api(typeof(Kinect1Tests).Assembly, "Nothing.Here"));
        StringAssert.Contains(ex.Message, "KinectSensor");
        using var wrong = new Kinect1Sensor(w.Engine, () => new Kinect1Api(typeof(Kinect1Tests).Assembly, "Nothing.Here"));
        wrong.Start();
        Assert.IsTrue(SpinWait.SpinUntil(() => wrong.Presence == SensorPresence.NoRuntime, 2000));
        StringAssert.Contains(wrong.Status, "not supported");
    }

    private sealed class StubSensor : ISensor
    {
        public SensorPresence Presence { get; set; }
        public bool Available => Presence == SensorPresence.Ready;
        public string Status { get; set; } = "";
        public float SensorHeight { get; set; }
        public bool HandShapes { get; set; } = true;
        public event Action? StatusChanged;
        public void Raise() => StatusChanged?.Invoke();
        public void Start() { }
        public void Dispose() { }
    }

    [TestMethod]
    public void TheAppUsesWhicheverKinectIsPluggedIn()
    {
        var v2 = new StubSensor { Presence = SensorPresence.NoRuntime, Status = "v2 missing" };
        var v1 = new StubSensor { Presence = SensorPresence.NoRuntime, Status = "v1 missing", HandShapes = false };
        var chooser = new SensorChooser(v2, v1);
        int changes = 0;
        chooser.StatusChanged += () => changes++;

        Assert.AreEqual(SensorChooser.NoRuntimeText, chooser.Status, "neither SDK installed: say what to install");
        v2.Presence = v1.Presence = SensorPresence.Searching;
        Assert.AreEqual(SensorChooser.SearchingText, chooser.Status, "both installed, nothing plugged in");

        v1.Presence = SensorPresence.Found;
        v1.Status = "Kinect v1 found, but it has no power";
        Assert.AreEqual(v1.Status, chooser.Status, "a v1 needing attention is more useful to hear about than a missing v2");

        v1.Presence = SensorPresence.Ready;
        v1.SensorHeight = 1.1f;
        v1.Raise();
        Assert.IsTrue(chooser.Available);
        Assert.AreEqual(1.1f, chooser.SensorHeight);
        Assert.IsFalse(chooser.HandShapes, "with the Kinect v1 in use, hand shapes cannot be seen");
        Assert.AreEqual(1, changes, "status changes from either sensor are passed on");

        v2.Presence = SensorPresence.Ready;
        v2.Status = "Kinect v2 connected";
        v2.Raise();
        Assert.AreSame(v2, chooser.Active, "with both ready, the Kinect v2 wins");
        Assert.AreEqual("Kinect v2 connected", chooser.Status);
        Assert.IsTrue(chooser.HandShapes);
    }
}
