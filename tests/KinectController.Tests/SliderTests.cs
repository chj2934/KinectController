using System.Numerics;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;
using KinectController.Core.Simulation;

namespace KinectController.Tests;

/// <summary>Records what the engine asks of the hand slider's output.</summary>
internal sealed class FakeSliderOutput : ISliderOutput
{
    public int Begins, Ends;
    public SliderAxis Axis;
    public double Offset;
    public readonly List<SliderAxis> Axes = new();

    public void Begin()
    {
        Begins++;
        Axis = SliderAxis.None;
        Offset = 0;
    }

    public void Move(SliderAxis axis, double offset)
    {
        Axis = axis;
        Offset = offset;
        Axes.Add(axis);
    }

    public void End() => Ends++;
}

[TestClass]
public class HandSliderTests
{
    // Hand offsets from the shoulder (right, up, forward), as the synthetic body takes them.
    private static readonly Vector3 Out = new(-0.08f, -0.12f, 0.33f); // right hand out in front of the chest, elbow bent
    private static readonly Vector3 R = SyntheticBody.RestRight, L = SyntheticBody.RestLeft;
    private static Vector3 Up(float metres) => Out + new Vector3(0, metres, 0);
    private static Vector3 Side(float metres) => Out + new Vector3(metres, 0, 0);

    private static World NewWorld(out FakeSliderOutput output, Action<SliderSettings>? configure = null)
    {
        var w = new World();
        var s = w.Store.Config.Settings.Slider;
        s.Enabled = true;
        configure?.Invoke(s);
        w.Slider = output = new FakeSliderOutput();
        return w;
    }

    private static Stage Enter(World w, int seed = 3, float yaw = 0f, Action<SyntheticBody>? setup = null)
    {
        var st = new Stage(seed, x: 0.3f, z: 2.6f, yaw: yaw, setup: setup);
        w.Feed(st.Hold(0.4));
        return st;
    }

    private static void TakeHold(World w, Stage st, Vector3? at = null, double hold = 0.9)
    {
        w.Feed(st.MoveTo(at ?? Out, L, 0.6));
        w.Feed(st.Hold(hold));
    }

    [TestMethod]
    public void AFlatHandMovedUpAndDownTurnsTheVolume()
    {
        using var w = NewWorld(out var output);
        w.Start();
        var st = Enter(w);

        TakeHold(w, st);
        Assert.AreEqual(1, output.Begins, "holding a flat hand still in front of the chest takes hold");
        Assert.AreEqual(SliderPhase.Active, w.Engine.Live.Slider?.Phase);

        w.Feed(st.MoveTo(Up(0.16f), L, 0.8));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(SliderAxis.Volume, output.Axis);
        Assert.AreEqual(0.40, output.Offset, 0.05, "16 cm up is 40% of the 40 cm travel");
        Assert.IsTrue(output.Axes.All(a => a == SliderAxis.Volume), "it never switched to scrubbing");

        // Closing the hand lets go without nudging the volume on the way.
        w.Feed(st.MoveTo(Up(0.16f), L, 0.2, HandPose.Closed));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(1, output.Ends);
        Assert.AreEqual(0.40, output.Offset, 0.05);
        Assert.IsNull(w.Engine.Live.Slider);

        // Opening it again takes hold again, from wherever the hand is now.
        w.Feed(st.MoveTo(Up(0.16f), L, 0.2, HandPose.Open));
        w.Feed(st.Hold(0.9));
        Assert.AreEqual(2, output.Begins);
        w.Feed(st.MoveTo(Up(0.06f), L, 0.6));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(-0.25, output.Offset, 0.05, "10 cm down");
        Assert.AreEqual(0, w.Triggers().Count);
    }

    [TestMethod]
    public void QuickMovesTurnTheVolumeJustAsFar()
    {
        using var w = NewWorld(out var output);
        w.Start();
        var st = Enter(w);

        TakeHold(w, st);
        w.Feed(st.MoveTo(Up(0.16f), L, 0.15)); // a flick: 16 cm in a sixth of a second, well over 1 m/s at its fastest
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(SliderAxis.Volume, output.Axis);
        Assert.AreEqual(0.40, output.Offset, 0.05, "a quick move up turns it up as far as a slow one");

        w.Feed(st.MoveTo(Up(-0.04f), L, 0.15)); // and a quick 20 cm down
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(-0.10, output.Offset, 0.05);

        w.Feed(st.MoveTo(R, L, 0.3)); // drop the hand to let go
        w.Feed(st.Hold(0.4));
        Assert.AreEqual(1, output.Ends);
        Assert.AreEqual(-0.10, output.Offset, 0.04, "the drop is taken back, the quick moves before it are not");
    }

    [TestMethod]
    public void SidewaysMovesThroughTheSongAndToYourRightIsLater()
    {
        // Turned well away from the sensor: "right" is the person's right, not the room's.
        using var w = NewWorld(out var output, s => s.ScrubSecondsPer10Cm = 15);
        w.Start();
        var st = Enter(w, yaw: 0.5f);

        TakeHold(w, st);
        w.Feed(st.MoveTo(Side(0.12f), L, 0.8));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(SliderAxis.Scrub, output.Axis);
        Assert.AreEqual(18, output.Offset, 2.5, "12 cm to the right is 18 s later");

        w.Feed(st.MoveTo(Side(-0.08f), L, 0.8));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(-12, output.Offset, 2.5, "back past the start is earlier");
        Assert.IsTrue(output.Axes.All(a => a == SliderAxis.Scrub), "once sideways, up and down wobble does not touch the volume");
    }

    [TestMethod]
    public void DroppingTheHandLetsGoWithoutTurningTheVolumeDown()
    {
        using var w = NewWorld(out var output);
        w.Start();
        var st = Enter(w);

        TakeHold(w, st);
        w.Feed(st.MoveTo(Up(0.08f), L, 0.6));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(0.20, output.Offset, 0.04);

        w.Feed(st.MoveTo(R, L, 0.35)); // let the arm fall to the side
        w.Feed(st.Hold(0.5));
        Assert.AreEqual(1, output.Ends);
        Assert.AreEqual(0.20, output.Offset, 0.04, "the drop itself is not a slider movement");

        // And it does not take hold again while the hand hangs there.
        w.Feed(st.Hold(2));
        Assert.AreEqual(1, output.Begins);
    }

    [TestMethod]
    public void EverydayMovementsDoNotTakeHold()
    {
        foreach (bool kinect1 in new[] { false, true })
        {
            using var w = NewWorld(out var output);
            w.Start();
            if (kinect1) w.Engine.HandShapesVisible = false;
            var st = Enter(w, setup: kinect1 ? b => b.UnknownHands = 1 : null);
            string sensor = kinect1 ? "Kinect v1" : "Kinect v2";

            var moves = new List<(string, Motion, double)>
            {
                ("wave", Motions.Wave(), 0.3),
                // People freeze at the end of a gesture (they are told to when recording one).
                ("headphone throw, then freeze", Motions.HeadphoneThrow(), 1.5),
                ("throw aimed low, then freeze", Motions.HeadphoneThrow(new Vector3(0.05f, -0.20f, 0.46f)), 1.5),
                ("push, then freeze", Motions.PushForward(), 1.5),
                ("hand up by the head (a pause pose)", new Motion().Add(0, R, L).Add(0.6, new Vector3(-0.05f, 0.22f, 0.07f), L), 1.5),
                ("fist held out in front", new Motion().Add(0, R, L).Add(0.6, Out, L, HandPose.Closed, HandPose.Closed), 2.0),
                ("hand waving about while talking", new Motion().Add(0, R, L).Add(0.5, Out, L).Add(0.9, Side(0.1f), L).Add(1.3, Up(0.08f), L)
                    .Add(1.7, Side(-0.06f), L).Add(2.1, Out, L).Add(2.5, Side(0.12f), L), 0.2),
            };
            for (int i = 0; i < Motions.Fidgets().Length; i++) moves.Add(($"fidget {i}", Motions.Fidgets()[i], 0.5));

            foreach (var (name, motion, hold) in moves)
            {
                var frames = st.Perform(motion, hold);
                foreach (var f in frames)
                {
                    w.Engine.OnBodyFrame(f, f.Time);
                    Assert.AreNotEqual(SliderPhase.Active, w.Engine.Live.Slider?.Phase, $"{sensor}: {name} took hold of the slider");
                }
                w.Feed(st.Rest(0.5));
                w.Feed(st.Hold(0.4));
            }
            Assert.AreEqual(0, output.Begins);
        }
    }

    [TestMethod]
    public void PointingAtATargetIsPointingNotTheSlider()
    {
        using var w = NewWorld(out var output);
        // A target low in front, so that pointing at it puts the hand right where the slider is taken.
        var tvPos = new Vector3(0.6f, -0.1f, 0.9f);
        var tv = w.AddTarget("TV", tvPos);
        w.AddPointRule(tv, ConfirmKind.Dwell, "MediaNext");
        w.Start();
        var st = Enter(w);

        // Elbow bent, like the slider, so it is the pointing and nothing else that keeps the slider away.
        var aim = st.Body.OffsetOnSightLine(Hand.Right, tvPos, reach: 0.42f);
        w.Feed(st.MoveTo(aim, L, 0.6));
        var frames = st.Hold(2.5);
        w.Feed(frames);
        Assert.IsTrue(w.Runner.WaitFor(1), "keeping on pointing should still run the pointing rule");
        CollectionAssert.Contains(w.Runner.Ran.ToList(), "MediaNext");
        Assert.AreEqual(0, output.Begins, "the slider must not take hold of a hand that is pointing at a target");
    }

    [TestMethod]
    public void GesturesAndPointingWaitWhileTheSliderIsHeld()
    {
        // A gesture that is exactly what working the slider looks like: hand out, a pause, then up.
        var lift = new Motion().Add(0, R, L).Add(0.5, Out, L).Add(1.4, Out, L).Add(2.2, Up(0.16f), L);
        GestureDef Teach(World w)
        {
            var teacher = new Stage(40, x: 0.3f, z: 2.6f);
            var examples = Enumerable.Range(0, 5).Select(i => teacher.Demonstrate(lift.Vary(new Random(i), wobble: 0.015f))).ToList();
            var g = w.AddGesture("Lift", examples);
            w.AddGestureRule(g, "VolumeUp");
            return g;
        }
        void Act(World w, Stage st)
        {
            w.Feed(st.Perform(lift, 0.4));
            w.Feed(st.MoveTo(Up(0.16f), L, 0.2, HandPose.Closed));
            w.Feed(st.Hold(0.4));
            w.Feed(st.Rest());
            w.Feed(st.Hold(0.5));
        }

        // Without the slider the movement is recognised (so the check below means something)...
        using (var plain = NewWorld(out _, s => s.Enabled = false))
        {
            Teach(plain);
            plain.Start();
            Act(plain, Enter(plain));
            Assert.IsTrue(plain.Triggers().Any(t => t.Contains("Lift")), "the gesture should be recognised when the slider is off");
        }

        // ...but with the slider on, the same movement works the slider and nothing else.
        using var w = NewWorld(out var output);
        Teach(w);
        w.Start();
        Act(w, Enter(w));
        Assert.AreEqual(1, output.Begins);
        Assert.AreEqual(0.40, output.Offset, 0.06);
        Assert.AreEqual(0, w.Triggers().Count, "no gesture while the slider is held: " + string.Join("; ", w.Triggers()));
    }

    [TestMethod]
    public void PausedTheSliderShowsButChangesNothing()
    {
        using var w = NewWorld(out var output);
        w.Start();
        w.Engine.Armed = false;
        var st = Enter(w);

        TakeHold(w, st);
        Assert.AreEqual(SliderPhase.Active, w.Engine.Live.Slider?.Phase, "it still shows on the Live screen");
        w.Feed(st.MoveTo(Up(0.16f), L, 0.8));
        Assert.AreEqual(0, output.Begins);
        Assert.AreEqual(0, output.Axes.Count);
        lock (w.Log) Assert.IsTrue(w.Log.Any(e => e.Text.Contains("paused")));
    }

    [TestMethod]
    public void OnlyTheChosenHandTakesHold()
    {
        using var w = NewWorld(out var output, s => s.Hand = SliderHand.Left);
        w.Start();
        var st = Enter(w);

        TakeHold(w, st);
        Assert.AreEqual(0, output.Begins, "the right hand is not the slider hand");
        w.Feed(st.Rest());
        var leftOut = new Vector3(-Out.X, Out.Y, Out.Z);
        w.Feed(st.MoveTo(R, leftOut, 0.6));
        w.Feed(st.Hold(0.9));
        Assert.AreEqual(1, output.Begins);
        Assert.AreEqual(Hand.Left, w.Engine.Live.Slider?.Hand);
    }

    [TestMethod]
    public void AKinectV1TakesHoldAtChestHeightAndLetsGoWhenTheHandDrops()
    {
        using var w = NewWorld(out var output);
        w.Start();
        w.Engine.HandShapesVisible = false;
        var st = Enter(w, setup: b => b.UnknownHands = 1);

        // Low in front of the body (where a phone or a cup is held) is not enough without seeing an open hand.
        TakeHold(w, st, hold: 2.0);
        Assert.AreEqual(0, output.Begins);

        // At chest height, held still for a second, it is.
        var chest = Up(0.10f);
        w.Feed(st.MoveTo(chest, L, 0.4));
        w.Feed(st.Hold(0.6));
        Assert.AreEqual(0, output.Begins, "a Kinect v1 asks for a longer hold");
        w.Feed(st.Hold(0.7));
        Assert.AreEqual(1, output.Begins);

        w.Feed(st.MoveTo(chest + new Vector3(0, 0.12f, 0), L, 0.6));
        w.Feed(st.Hold(0.3));
        Assert.AreEqual(0.30, output.Offset, 0.05);
        w.Feed(st.Rest(0.35));
        w.Feed(st.Hold(0.4));
        Assert.AreEqual(1, output.Ends);
        Assert.AreEqual(0.30, output.Offset, 0.05);
    }
}

[TestClass]
public class MediaControlTests
{
    private sealed class FakeVolume : IVolumeControl
    {
        public volatile float Level;
        public string Name => "Speakers";
        public float Read() => Level;
        public void Write(float level) => Level = level;
        public string Format(float level) => $"{Math.Round(level * 100)}%";
    }

    private sealed class FakePlayer : IMediaPlayer
    {
        public MediaNow? Now;
        public readonly List<double> Seeks = new();
        public Task<MediaNow?> NowAsync() => Task.FromResult(Now);

        public Task<bool> SeekAsync(TimeSpan position)
        {
            lock (Seeks) Seeks.Add(Math.Round(position.TotalSeconds, 2));
            return Task.FromResult(true);
        }

        public List<double> Seen()
        {
            lock (Seeks) return Seeks.ToList();
        }
    }

    private sealed class FakeClock
    {
        private long _ticks = 100_000;
        public double Now => Interlocked.Read(ref _ticks) / 1000.0;
        public void Advance(double seconds) => Interlocked.Add(ref _ticks, (long)(seconds * 1000));
    }

    private static MediaControl Make(SliderSettings s, IVolumeControl? volume, IMediaPlayer? player, List<(LogKind Kind, string Text)> reports, FakeClock? clock = null)
    {
        var mc = new MediaControl(() => s, _ => volume, player, clock == null ? null : () => clock.Now);
        mc.Report += (k, t) => { lock (reports) reports.Add((k, t)); };
        return mc;
    }

    private static void Until(Func<bool> condition, string what) => Assert.IsTrue(SpinWait.SpinUntil(condition, 3000), what);

    [TestMethod]
    public void VolumeFollowsTheHandFromWhereItWas()
    {
        var volume = new FakeVolume { Level = 0.5f };
        var reports = new List<(LogKind Kind, string Text)>();
        using var mc = Make(new SliderSettings { Enabled = true, Scrub = false }, volume, null, reports);

        mc.Begin();
        Until(() => mc.Feedback.Holding && mc.Feedback.VolumeText == "50%", "shows the volume as soon as the hand takes hold");
        mc.Move(SliderAxis.Volume, 0.2);
        Until(() => Math.Abs(volume.Level - 0.7f) < 0.001f, "0.5 + 0.2");
        mc.Move(SliderAxis.Volume, 0.8);
        Until(() => volume.Level == 1f, "stops at full");
        mc.Move(SliderAxis.Volume, -0.9);
        Until(() => volume.Level == 0f, "stops at silent");
        mc.Move(SliderAxis.Volume, -0.1);
        mc.End();
        Until(() => { lock (reports) return reports.Count == 1; }, "one line for the activity list");
        Assert.AreEqual(0.4f, volume.Level, 0.001f);
        Assert.AreEqual((LogKind.Action, "Hand slider: volume 50% → 40% · Speakers"), reports[0]);
        Assert.IsFalse(mc.Feedback.Holding);
    }

    [TestMethod]
    public void ScrubbingJumpsAFewTimesASecondFromWhereTheSongIs()
    {
        var clock = new FakeClock();
        var player = new FakePlayer { Now = new MediaNow("Spotify", "Song", Playing: true, CanSeek: true, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(300)) };
        var reports = new List<(LogKind Kind, string Text)>();
        using var mc = Make(new SliderSettings { Enabled = true, Volume = false }, null, player, reports, clock);

        mc.Begin();
        Until(() => mc.Feedback.Media != null, "reads what is playing when the hand takes hold");
        clock.Advance(5); // the song plays on while the hand gets going
        mc.Move(SliderAxis.Scrub, 10);
        Until(() => player.Seen().Count == 1, "first jump");
        Assert.AreEqual(75, player.Seen()[0], 0.01, "60 s + 5 s played + 10 s moved");

        mc.Move(SliderAxis.Scrub, 10.4);
        Thread.Sleep(100);
        Assert.AreEqual(1, player.Seen().Count, "too small a move to bother the player with");

        mc.Move(SliderAxis.Scrub, 20);
        Thread.Sleep(100);
        Assert.AreEqual(1, player.Seen().Count, "waits its turn: a few jumps a second at most");
        clock.Advance(0.3);
        Until(() => player.Seen().Count == 2, "then jumps by the rest");
        Assert.AreEqual(85.3, player.Seen()[1], 0.01, "75 s + 0.3 s played + 10 s more");

        clock.Advance(0.3);
        mc.Move(SliderAxis.Scrub, -200);
        Until(() => player.Seen().Count == 3, "back to the start");
        Assert.AreEqual(0, player.Seen()[2]);

        mc.End();
        Until(() => { lock (reports) return reports.Count == 1; }, "one line for the activity list");
        Assert.AreEqual((LogKind.Action, "Hand slider: moved Spotify from 1:00 to 0:00"), reports[0]);
    }

    [TestMethod]
    public void PlayersThatCannotMoveAreReportedNotForced()
    {
        foreach (var (now, expect) in new[]
                 {
                     (new MediaNow("Radio", "Live", true, false, TimeSpan.Zero, TimeSpan.Zero), "Radio does not let other apps move"),
                     ((MediaNow?)null, "Nothing is playing"),
                 })
        {
            var player = new FakePlayer { Now = now };
            var reports = new List<(LogKind Kind, string Text)>();
            using var mc = Make(new SliderSettings { Enabled = true, Volume = false }, null, player, reports);
            mc.Begin();
            mc.Move(SliderAxis.Scrub, 30);
            mc.End();
            Until(() => { lock (reports) return reports.Count == 1; }, "says why nothing happened");
            Assert.AreEqual(LogKind.Error, reports[0].Kind);
            StringAssert.Contains(reports[0].Text, expect);
            Assert.AreEqual(0, player.Seen().Count);
        }
    }

    [TestMethod]
    public void AVoicemeeterFaderMovesInEvenDecibelSteps()
    {
        var api = new FakeVoicemeeter();
        api.Values["Strip[5].Gain"] = -12f;
        using var vm = new VoicemeeterClient(api);
        var fader = new VoicemeeterVolume(vm, "Strip[5]", "Virtual input 1");
        Assert.AreEqual(0.8f, fader.Read(), 0.001f, "-12 dB is 80% of the way from -60 dB to 0 dB");
        fader.Write(0.9f);
        Assert.AreEqual("Strip[5].Gain=-6;", api.Scripts[^1]);
        Assert.AreEqual("Voicemeeter Virtual input 1", fader.Name);

        // A fader already pushed past 0 dB is never raised further.
        api.Values["Strip[5].Gain"] = 6f;
        var reports = new List<(LogKind Kind, string Text)>();
        using var mc = Make(new SliderSettings { Enabled = true, Scrub = false }, fader, null, reports);
        mc.Begin();
        mc.Move(SliderAxis.Volume, 0.3);
        mc.Move(SliderAxis.Volume, 0.35);
        Until(() => api.Scripts.Count >= 2, "wrote the fader");
        mc.Move(SliderAxis.Volume, -0.2);
        mc.End();
        Until(() => { lock (reports) return reports.Count == 1; }, "finished");
        Assert.IsTrue(api.Scripts.Skip(1).All(s => s is "Strip[5].Gain=6;" or "Strip[5].Gain=-6;"), string.Join(" ", api.Scripts));
        Assert.AreEqual("Strip[5].Gain=-6;", api.Scripts[^1]);
    }

    [TestMethod]
    public void AllThreeVirtualInputsMoveTogetherAndKeepTheirBalance()
    {
        var api = new FakeVoicemeeter { Apply = true };
        api.Values["Strip[5].Gain"] = 0f;
        api.Values["Strip[6].Gain"] = -6f;
        api.Values["Strip[7].Gain"] = -12f;
        using var vm = new VoicemeeterClient(api);
        var s = new SliderSettings
        {
            Enabled = true, Scrub = false,
            Volumes =
            {
                new VolumeChannel { Id = "Strip[5]", Name = "Virtual input 1 (Voicemeeter Input)" },
                new VolumeChannel { Id = "Strip[6]", Name = "Virtual input 2 (Voicemeeter AUX Input)" },
                new VolumeChannel { Id = "Strip[7]", Name = "Virtual input 3 (Voicemeeter VAIO3 Input)" },
                new VolumeChannel { Id = "Strip[5].A1=1;Bus[0]", Name = "not a fader" }, // must never reach Voicemeeter
            },
        };
        s.Volumes.RemoveAt(0); // the default Windows volume

        var volume = VolumeGroup.For(s, vm);
        Assert.IsInstanceOfType(volume, typeof(VolumeGroup));
        Assert.AreEqual(3, ((VolumeGroup)volume!).Members.Count);
        Assert.AreEqual("Voicemeeter virtual inputs 1, 2, 3", volume.Name);

        float Gain(int strip) { lock (api.Values) return api.Values[$"Strip[{strip}].Gain"]; }
        bool At(float a, float b, float c) => Gain(5) == a && Gain(6) == b && Gain(7) == c;
        var reports = new List<(LogKind Kind, string Text)>();
        using var mc = Make(s, volume, null, reports);
        mc.Begin();
        mc.Move(SliderAxis.Volume, -0.1);
        Until(() => At(-6, -12, -18), "each 6 dB down from where it was");
        mc.Move(SliderAxis.Volume, 0.5);
        Until(() => At(0, -6, -12), "up stops when the loudest reaches 0 dB, so the others stay where they were relative to it");
        mc.Move(SliderAxis.Volume, -1.2);
        Until(() => At(-60, -60, -60), "all the way down is silent for all of them");
        mc.Move(SliderAxis.Volume, -0.5);
        Until(() => At(-30, -36, -42), "and back up keeps the balance");
        mc.End();
        Until(() => { lock (reports) return reports.Count == 1; }, "one line for the activity list");
        StringAssert.Contains(reports[0].Text, "Voicemeeter virtual inputs 1, 2, 3");
        lock (api.Scripts) Assert.IsFalse(api.Scripts.Any(x => x.Contains("A1")), "junk in the settings must not reach Voicemeeter");
    }

    [TestMethod]
    public void TurningDownThenBackUpMovesAllThreeVirtualInputs()
    {
        // What happened for real: down worked, but on the next hold up the first fader jumped to full and the
        // others stayed put, because the first read after a change still gave the old level.
        var api = new LaggingVoicemeeter();
        foreach (int strip in new[] { 5, 6, 7 }) api.Set($"Strip[{strip}].Gain", 0f);
        using var vm = new VoicemeeterClient(api);
        var s = new SliderSettings
        {
            Enabled = true, Scrub = false,
            Volumes = new() { new() { Id = "Strip[5]" }, new() { Id = "Strip[6]" }, new() { Id = "Strip[7]" } },
        };
        var reports = new List<(LogKind Kind, string Text)>();
        using var mc = new MediaControl(() => s, x => VolumeGroup.For(x, vm), null);
        mc.Report += (k, t) => { lock (reports) reports.Add((k, t)); };
        bool All(float db) => new[] { 5, 6, 7 }.All(i => api.Live($"Strip[{i}].Gain") == db);

        mc.Begin();
        mc.Move(SliderAxis.Volume, -0.2);
        Until(() => All(-12), "down 12 dB together");
        mc.End();
        Until(() => { lock (reports) return reports.Count == 1; }, "first hold done");

        mc.Begin();
        mc.Move(SliderAxis.Volume, 0.1);
        Until(() => All(-6), "back up 6 dB together, from where they really are: "
                             + string.Join(", ", new[] { 5, 6, 7 }.Select(i => api.Live($"Strip[{i}].Gain"))));
        mc.End();
        Until(() => { lock (reports) return reports.Count == 2; }, "second hold done");
    }

    [TestMethod]
    public void GroupsHaveShortNames()
    {
        static VolumeChannel C(string id, string? name = null) => new() { Id = id, Name = name };
        Assert.AreEqual("Windows volume and Voicemeeter Virtual input 1",
            VolumeGroup.NameOf(new[] { C("Windows"), C("Strip[5]", "Virtual input 1 (Voicemeeter Input)") }));
        Assert.AreEqual("Voicemeeter output A1, output A2",
            VolumeGroup.NameOf(new[] { C("Bus[0]", "output A1 (Sceptre M25 (NVIDIA High Definition Audio))"), C("Bus[1]", "output A2 (Headphones)") }));
        Assert.AreEqual("Voicemeeter Strip[0], Bus[3]", VolumeGroup.NameOf(new[] { C("Strip[0]"), C("Bus[3]") }));
        Assert.IsNull(VolumeGroup.For(new SliderSettings { Volumes = new() }, new VoicemeeterClient(new FakeVoicemeeter())), "nothing ticked");
    }

    [TestMethod]
    public void ASingleFaderChosenBeforeIsKeptAfterTheUpgrade()
    {
        string folder = Path.Combine(Path.GetTempPath(), "kc-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "config.json"),
                """{ "Settings": { "Slider": { "Enabled": true, "VolumeTarget": "Voicemeeter", "VoicemeeterChannel": "Strip[5]", "VoicemeeterChannelName": "Virtual input 1 (Voicemeeter Input)" } } }""");
            var store = new ConfigStore(folder);
            store.Load();
            var v = store.Config.Settings.Slider.Volumes;
            Assert.AreEqual(1, v.Count);
            Assert.AreEqual("Strip[5]", v[0].Id);
            Assert.AreEqual("Virtual input 1 (Voicemeeter Input)", v[0].Name);
            Assert.IsTrue(store.Config.Settings.Slider.Enabled);

            store.Save();
            string saved = File.ReadAllText(Path.Combine(folder, "config.json"));
            Assert.IsFalse(saved.Contains("VoicemeeterChannel"), "the old setting is not written back");
            var again = new ConfigStore(folder);
            again.Load();
            Assert.AreEqual("Strip[5]", again.Config.Settings.Slider.Volumes.Single().Id);

            File.WriteAllText(Path.Combine(folder, "config.json"), """{ "Settings": { "Slider": { "VolumeTarget": "Windows" } } }""");
            again.Load();
            Assert.AreEqual(VolumeChannel.Windows, again.Config.Settings.Slider.Volumes.Single().Id);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>
    /// Behaves like Voicemeeter's remote API: settings take effect at once, but the values it hands out are a copy
    /// that is only brought up to date when asked whether anything changed, and only once it answers "nothing new".
    /// </summary>
    internal sealed class LaggingVoicemeeter : IVoicemeeterApi
    {
        private readonly Dictionary<string, float> _live = new(), _copy = new();
        private int _pending; // 0 nothing new; 1 changed, not yet reported; 2 reported, copy on the next ask

        public void Set(string name, float value)
        {
            lock (_live) { _live[name] = value; _copy[name] = value; }
        }

        public float Live(string name)
        {
            lock (_live) return _live[name];
        }

        public int Login() => 0;
        public int Logout() => 0;
        public int GetVoicemeeterType(out int type) { type = 3; return 0; }

        public int IsParametersDirty()
        {
            lock (_live)
            {
                if (_pending == 1) { _pending = 2; return 1; }
                if (_pending == 2) foreach (var (k, v) in _live) _copy[k] = v;
                _pending = 0;
                return 0;
            }
        }

        public int GetFloat(string name, out float value)
        {
            lock (_live) return _copy.TryGetValue(name, out value) ? 0 : -3;
        }

        public int GetString(string name, out string value) { value = ""; return 0; }

        public int SetParameters(string script)
        {
            lock (_live)
            {
                foreach (var (name, value) in VoicemeeterClient.Parse(script))
                    _live[name] = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                _pending = 1;
            }
            return 0;
        }
    }

    private sealed class FakeVoicemeeter : IVoicemeeterApi
    {
        public readonly Dictionary<string, float> Values = new();
        public readonly List<string> Scripts = new();
        /// <summary>Whether settings written take effect (so they can be read back).</summary>
        public bool Apply;
        public int Login() => 0;
        public int Logout() => 0;
        public int GetVoicemeeterType(out int type) { type = 3; return 0; }
        public int IsParametersDirty() => 0;
        public int GetFloat(string name, out float value)
        {
            lock (Values) return Values.TryGetValue(name, out value) ? 0 : -3;
        }

        public int GetString(string name, out string value) { value = ""; return 0; }

        public int SetParameters(string script)
        {
            lock (Scripts) Scripts.Add(script);
            if (Apply)
                foreach (var (name, value) in VoicemeeterClient.Parse(script))
                    lock (Values) Values[name] = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            return 0;
        }
    }
}
