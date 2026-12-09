using System.Diagnostics;
using System.Numerics;
using KinectController.Core;
using KinectController.Core.Recognition;
using KinectController.Core.Simulation;

namespace KinectController.Tests;

[TestClass]
public class RecognitionTests
{
    /// <summary>Demonstrations by a person standing in different places, facing slightly different ways, never moving quite the same.</summary>
    internal static List<GestureExample> Demos(Func<Motion> motion, int count, int seed)
    {
        var rng = new Random(seed);
        var list = new List<GestureExample>();
        for (int i = 0; i < count; i++)
        {
            var stage = new Stage(seed + i, (float)(rng.NextDouble() - 0.5), 2.2f + (float)rng.NextDouble(), (float)(rng.NextDouble() - 0.5) * 0.6f);
            list.Add(stage.Demonstrate(motion().Vary(rng)));
        }
        return list;
    }

    private static Motion Scale(Motion m, double k)
    {
        var s = new Motion();
        foreach (var key in m.Keys) s.Keys.Add(key with { T = key.T * k });
        return s;
    }

    private static float FaceToward(Stage s, Vector3 target) =>
        MathF.Atan2(target.X - s.Body.Position.X, -(target.Z - s.Body.Position.Z));

    [TestMethod]
    public void RecognisesTrainedGesturesAndIgnoresEverydayMovement()
    {
        using var w = new World();
        var thr = w.AddGesture("throw", Demos(() => Motions.HeadphoneThrow(), 5, 100));
        var wave = w.AddGesture("wave", Demos(Motions.Wave, 5, 200));
        w.AddGestureRule(thr, "THROW");
        w.AddGestureRule(wave, "WAVE");
        w.Start();

        foreach (var m in w.Engine.Models)
            Console.WriteLine($"{m.Def.Name}: threshold {m.Threshold:F3}, focuses on {m.FocusText}, {m.Positives.Count} templates");
        CollectionAssert.AreEquivalent(new[] { BodyPart.RightArm, BodyPart.LeftArm }, w.Engine.Models[0].Focus, "the headphone throw uses both arms");
        CollectionAssert.AreEquivalent(new[] { BodyPart.RightArm }, w.Engine.Models[1].Focus, "the wave only uses the right arm");

        var rng = new Random(7);
        var s = new Stage(900, 0.3f, 2.8f, 0.2f);
        w.Feed(s.Hold(1.5));
        foreach (var fidget in Motions.Fidgets())
        {
            w.Feed(s.Perform(fidget.Vary(rng)));
            w.Feed(s.Hold(0.5));
        }
        Assert.AreEqual(0, w.Triggers().Count, "everyday movement must not trigger anything: " + string.Join(" | ", w.Triggers()));

        // A fresh throw, then held at full stretch for a while: exactly one trigger.
        w.Feed(s.Perform(Motions.HeadphoneThrow().Vary(rng), 1.2));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(1, w.Triggers().Count, string.Join(" | ", w.Triggers()));
        StringAssert.Contains(w.Triggers()[0], "THROW");

        w.Feed(s.Perform(Motions.Wave().Vary(rng), 0.4));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(2, w.Triggers().Count, string.Join(" | ", w.Triggers()));
        StringAssert.Contains(w.Triggers()[1], "WAVE");

        // Performed much slower and much faster than it was taught.
        w.Feed(s.Perform(Scale(Motions.HeadphoneThrow().Vary(rng, 0), 1.5), 0.4));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        w.Feed(s.Perform(Scale(Motions.HeadphoneThrow().Vary(rng, 0), 0.7), 0.4));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(4, w.Triggers().Count, string.Join(" | ", w.Triggers()));

        Assert.IsTrue(w.Runner.WaitFor(4));
        CollectionAssert.AreEqual(new[] { "THROW", "WAVE", "THROW", "THROW" }, w.Runner.Ran.ToArray());
    }

    [TestMethod]
    public void PausedEngineDetectsButRunsNothing()
    {
        using var w = new World();
        var wave = w.AddGesture("wave", Demos(Motions.Wave, 4, 300));
        w.AddGestureRule(wave, "WAVE");
        w.Start();
        w.Engine.Armed = false;

        var s = new Stage(42);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(Motions.Wave(), 0.5));
        Assert.AreEqual(1, w.Triggers().Count);
        StringAssert.Contains(w.Triggers()[0], "paused");
        Thread.Sleep(100);
        Assert.AreEqual(0, w.Runner.Ran.Count);
    }

    [TestMethod]
    public void ThrowIsRoutedByWhereItIsAimed()
    {
        using var w = new World();
        var tvPos = new Vector3(1.6f, 0.1f, 0.4f);
        var deskPos = new Vector3(-1.7f, -0.3f, 1.2f);
        var tv = w.AddTarget("TV", tvPos);
        var desk = w.AddTarget("Desk", deskPos);
        var thr = w.AddGesture("throw", Demos(() => Motions.HeadphoneThrow(), 5, 400));
        w.AddGestureRule(thr, "TO-TV", tv);
        w.AddGestureRule(thr, "TO-DESK", desk);
        w.Start();

        foreach (var t in w.Engine.Targets)
        {
            var truth = t.Def.Name == "TV" ? tvPos : deskPos;
            Console.WriteLine($"{t.Def.Name}: placed at {t.Position}, off by {(t.Position - truth).Length():F2} m, rays converge within {t.SpreadMetres:F2} m");
            Assert.IsTrue(t.Triangulated);
            Assert.IsTrue((t.Position - truth).Length() < 0.3f, $"{t.Def.Name} is {(t.Position - truth).Length():F2} m from where it really is");
        }

        var rng = new Random(11);
        var s = new Stage(77, 0.2f, 2.6f);
        w.Feed(s.Hold(1));

        foreach (var (target, expect) in new[] { (tvPos, "TO-TV"), (deskPos, "TO-DESK"), (tvPos, "TO-TV") })
        {
            // Turn to face the target, as people do, and throw at it.
            s.Body.Yaw = FaceToward(s, target);
            w.Feed(s.Hold(0.8));
            int before = w.Triggers().Count;
            w.Feed(s.Perform(Motions.HeadphoneThrow(s.Body.OffsetToward(Hand.Right, target)).Vary(rng, 0.15f, 0.02f), 0.5));
            w.Feed(s.Rest());
            w.Feed(s.Hold(0.5));
            Assert.AreEqual(before + 1, w.Triggers().Count, "expected one trigger for " + expect + ": " + string.Join(" | ", w.Triggers()));
            StringAssert.Contains(w.Triggers()[^1], expect);
        }

        // Thrown into the gap between the targets: aimed at neither, so neither rule fires.
        s.Body.Yaw = -0.18f; // facing between the two targets, more than 40 degrees from either
        w.Feed(s.Hold(0.8));
        int count = w.Triggers().Count;
        w.Feed(s.Perform(Motions.HeadphoneThrow().Vary(rng), 0.5));
        w.Feed(s.Rest());
        Assert.AreEqual(count, w.Triggers().Count);
        lock (w.Log) Assert.IsTrue(w.Log.Any(e => e.Kind == LogKind.Info && e.Text.Contains("not aimed")));
    }

    [TestMethod]
    public void PointAndSnapFiresOnlyForTheTargetPointedAt()
    {
        using var w = new World();
        var lampPos = new Vector3(-1.5f, -0.2f, 1.5f);
        var tvPos = new Vector3(1.6f, 0.1f, 0.4f);
        var lamp = w.AddTarget("Lamp", lampPos);
        var tv = w.AddTarget("TV", tvPos);
        w.AddPointRule(lamp, ConfirmKind.Snap, "LAMP");
        w.AddPointRule(tv, ConfirmKind.Snap, "TV");
        w.Start();

        var s = new Stage(5, 0.1f, 2.6f);
        var frames = new List<BodyFrame>();
        var snaps = new List<double>();
        void Snap() => snaps.Add(s.T);

        frames.AddRange(s.Hold(1.0)); Snap();                                   // 1: snap with arms down -> nothing
        frames.AddRange(s.Hold(0.6));
        frames.AddRange(s.MoveTo(s.Body.OffsetOnSightLine(Hand.Right, lampPos), SyntheticBody.RestLeft));
        frames.AddRange(s.Hold(0.5)); Snap();                                   // 2: pointing at the lamp -> LAMP
        frames.AddRange(s.Hold(1.3)); Snap();                                   // 3: still pointing -> LAMP again
        frames.AddRange(s.Hold(0.4));
        frames.AddRange(s.MoveTo(s.Body.OffsetOnSightLine(Hand.Right, tvPos), SyntheticBody.RestLeft));
        frames.AddRange(s.Hold(0.5)); Snap();                                   // 4: pointing at the TV -> TV
        frames.AddRange(s.Hold(0.4));
        frames.AddRange(s.Rest());
        frames.AddRange(s.Hold(1.0)); Snap();                                   // 5: arms down again -> nothing
        frames.AddRange(s.Hold(0.6));

        var audio = Audio.Room(s.T + 0.1, new Random(3));
        foreach (var t in snaps) Audio.AddSnap(audio, t);

        int cursor = 0;
        foreach (var f in frames)
        {
            int until = Math.Min(audio.Length, (int)(f.Time * Audio.Rate));
            while (cursor < until)
            {
                int n = Math.Min(256, until - cursor);
                w.Engine.OnAudio(audio.AsSpan(cursor, n), (cursor + n) / (double)Audio.Rate);
                cursor += n;
            }
            w.Engine.OnBodyFrame(f, f.Time);
        }

        Assert.IsTrue(w.Runner.WaitFor(3));
        Thread.Sleep(50);
        CollectionAssert.AreEqual(new[] { "LAMP", "LAMP", "TV" }, w.Runner.Ran.ToArray(), string.Join(" | ", w.Triggers()));
    }

    [TestMethod]
    public void HoldingAPointFiresADwellRuleOnce()
    {
        using var w = new World();
        var lampPos = new Vector3(-1.5f, -0.2f, 1.5f);
        var lamp = w.AddTarget("Lamp", lampPos);
        w.AddPointRule(lamp, ConfirmKind.Dwell, "LAMP");
        w.Start();

        var s = new Stage(5, 0.1f, 2.6f);
        w.Feed(s.Hold(0.5));
        w.Feed(s.MoveTo(s.Body.OffsetOnSightLine(Hand.Right, lampPos), SyntheticBody.RestLeft));
        w.Feed(s.Hold(1.0));
        Assert.AreEqual(0, w.Triggers().Count, "should not fire before the dwell time");
        w.Feed(s.Hold(3.0));
        Assert.AreEqual(1, w.Triggers().Count, "fires once however long the point is held");
    }

    [TestMethod]
    public void MirroredGestureWorksWithTheOtherHand()
    {
        using var w = new World();
        var wave = w.AddGesture("wave", Demos(Motions.Wave, 4, 500), g => g.Mirror = true);
        w.AddGestureRule(wave, "WAVE");
        w.Start();

        var right = Motions.Wave();
        var left = new Motion();
        foreach (var k in right.Keys)
            left.Keys.Add(k with { Right = new Vector3(-k.Left.X, k.Left.Y, k.Left.Z), Left = new Vector3(-k.Right.X, k.Right.Y, k.Right.Z) });

        var s = new Stage(61);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(left, 0.5));
        Assert.AreEqual(1, w.Triggers().Count, "left-handed wave should match the mirrored templates");
    }

    [TestMethod]
    public void PoseFiresOnceWhenHeldAndNotWhenPassedThrough()
    {
        using var w = new World();
        var up = Motions.RaiseBoth().Keys[^1];
        var examples = new List<GestureExample>();
        for (int i = 0; i < 3; i++)
        {
            var d = new Stage(600 + i, 0.2f * i, 2.4f + 0.2f * i);
            d.MoveTo(up.Right + new Vector3(0.02f * i, 0, 0), up.Left);
            examples.Add(GestureExample.From(d.Hold(1.0)));
        }
        var pose = w.AddGesture("hands up", examples, g => g.Kind = GestureKind.Pose);
        w.AddGestureRule(pose, "UP");
        w.Start();

        var s = new Stage(70);
        w.Feed(s.Hold(1));
        w.Feed(s.MoveTo(up.Right, up.Left, 0.5));   // up...
        w.Feed(s.Rest(0.5));                        // ...and straight back down: too brief
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(0, w.Triggers().Count, "passing through the pose is not holding it");

        w.Feed(s.MoveTo(up.Right, up.Left, 0.5));
        w.Feed(s.Hold(3));
        Assert.AreEqual(1, w.Triggers().Count, "held pose fires exactly once");

        w.Feed(s.Rest());
        w.Feed(s.Hold(1.5));
        w.Feed(s.MoveTo(up.Right, up.Left, 0.5));
        w.Feed(s.Hold(1.5));
        Assert.AreEqual(2, w.Triggers().Count, "fires again after the pose was left and re-entered");
    }

    [TestMethod]
    public void MarkingAFalseTriggerTeachesTheGestureToIgnoreIt()
    {
        using var w = new World();
        var push = w.AddGesture("push", Demos(Motions.PushForward, 5, 700), g => g.Sensitivity = 1.6);
        w.AddGestureRule(push, "PUSH");
        w.Start();

        // A lookalike: reaching forward, but low and off to the side.
        Motion Lookalike() => new Motion()
            .Add(0.00, SyntheticBody.RestRight, SyntheticBody.RestLeft)
            .Add(0.40, new Vector3(0.10f, -0.20f, 0.22f), SyntheticBody.RestLeft)
            .Add(0.75, new Vector3(0.18f, -0.10f, 0.47f), SyntheticBody.RestLeft);

        var s = new Stage(71);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(Lookalike(), 0.5));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(1, w.Triggers().Count, "precondition: with a loose threshold the lookalike is mistaken for the gesture");

        // The user clicks "that was wrong" on the log entry.
        LogEntry wrong;
        lock (w.Log) wrong = w.Log.Last(e => e.Kind == LogKind.Trigger);
        Assert.IsNotNull(wrong.Window);
        w.Store.Data(push.Id).Examples.Add(wrong.Window!);
        w.Engine.Rebuild();

        w.Feed(s.Hold(1));
        w.Feed(s.Perform(Lookalike().Vary(new Random(1), 0.1f, 0.015f), 0.5));
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.5));
        Assert.AreEqual(1, w.Triggers().Count, "the lookalike no longer triggers");

        float best = float.PositiveInfinity;
        foreach (var f in s.Perform(Motions.PushForward(), 0.5))
        {
            w.Engine.OnBodyFrame(f, f.Time);
            best = MathF.Min(best, w.Engine.Live.Meters[0].Score);
        }
        Console.WriteLine($"real push: best score {best:F3} against threshold {w.Engine.Models[0].Threshold:F3}, {w.Engine.Models[0].Negatives.Count} negative template(s)");
        Assert.AreEqual(2, w.Triggers().Count, "the real gesture still does");
    }

    [TestMethod]
    public void RecorderCutsEachDemonstrationOutOfTheStream()
    {
        var rec = new GestureRecorder(GestureKind.Motion, 3, 2, new NullFeedback());
        var rng = new Random(9);
        var s = new Stage(80);
        void Feed(List<BodyFrame> frames) => frames.ForEach(f => rec.Push(f, f.Time));

        Feed(s.Hold(3.0)); // countdown, then standing still
        Assert.AreEqual(RecPhase.WaitMotion, rec.Phase);

        var durations = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            var m = Motions.HeadphoneThrow().Vary(rng);
            durations.Add(m.Duration);
            Feed(s.Perform(m, 1.3));
            Feed(s.Rest());
            Feed(s.Hold(1.4));
        }

        Assert.AreEqual(RecPhase.Finished, rec.Phase);
        Assert.AreEqual(3, rec.Examples.Count);
        for (int i = 0; i < 3; i++)
        {
            Console.WriteLine($"demonstration {i + 1}: performed in {durations[i]:F2} s, recorded as {rec.Examples[i].Duration:F2} s");
            Assert.IsTrue(Math.Abs(rec.Examples[i].Duration - durations[i]) < 0.35, "recording should be trimmed to the movement");
        }

        // What it recorded is good enough to recognise the gesture afterwards.
        using var w = new World();
        var g = w.AddGesture("throw", rec.Examples);
        w.AddGestureRule(g, "THROW");
        w.Start();
        var p = new Stage(81, -0.3f, 3.0f);
        w.Feed(p.Hold(1));
        float best = float.PositiveInfinity;
        foreach (var f in p.Perform(Motions.HeadphoneThrow().Vary(rng), 0.5))
        {
            w.Engine.OnBodyFrame(f, f.Time);
            best = MathF.Min(best, w.Engine.Live.Meters[0].Score);
        }
        Console.WriteLine($"trained from 3 recorded demonstrations: new performance scores {best:F3} against threshold {w.Engine.Models[0].Threshold:F3}");
        Assert.AreEqual(1, w.Triggers().Count);
    }

    [TestMethod]
    public void LearnsWhichLimbCarriesTheGestureAndIgnoresTheRest()
    {
        // Every demonstration is the same right-hand wave, but the left hand is busy with something different each time.
        var rng = new Random(21);
        Vector3 Anywhere() => new((float)(rng.NextDouble() * 0.5 - 0.35), (float)(rng.NextDouble() * 0.6 - 0.4), (float)(rng.NextDouble() * 0.4));
        Motion WaveWithBusyLeft()
        {
            var m = new Motion();
            foreach (var k in Motions.Wave().Vary(rng).Keys) m.Keys.Add(k with { Left = k.T == 0 ? SyntheticBody.RestLeft : Anywhere() });
            return m;
        }

        using var w = new World();
        var takes = new List<GestureExample>();
        for (int i = 0; i < 6; i++) takes.Add(new Stage(800 + i, 0.1f * i, 2.4f).Demonstrate(WaveWithBusyLeft()));
        var wave = w.AddGesture("wave", takes);
        w.AddGestureRule(wave, "WAVE");
        w.Start();

        var model = w.Engine.Models[0];
        Console.WriteLine($"busy left hand: focuses on {model.FocusText}; threshold {model.Threshold:F3}; {model.UsedCount} of {model.ExampleCount} takes used");
        CollectionAssert.AreEquivalent(new[] { BodyPart.RightArm }, model.Focus, "the left hand moved a lot, but never the same way twice");
        Assert.AreEqual(6, model.UsedCount);
        Assert.IsTrue(model.BaseThreshold < 0.3f);

        var s = new Stage(830);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(WaveWithBusyLeft(), 0.5)); // waving while the other hand does something new again
        Assert.AreEqual(1, w.Triggers().Count, "the wave counts whatever the other hand is doing");
        w.Feed(s.Rest());
        w.Feed(s.Hold(1));

        var leftOnly = new Motion(); // the left hand flailing on its own is not the gesture
        foreach (var k in WaveWithBusyLeft().Keys) leftOnly.Keys.Add(k with { Right = SyntheticBody.RestRight });
        w.Feed(s.Perform(leftOnly, 0.5));
        Assert.AreEqual(1, w.Triggers().Count);
    }

    [TestMethod]
    public void AKickIsLearnedFromTheLegNotTheArms()
    {
        using var w = new World();
        var kick = w.AddGesture("kick", Demos(Motions.Kick, 5, 900));
        w.AddGestureRule(kick, "KICK");
        w.Start();

        var model = w.Engine.Models[0];
        Console.WriteLine($"kick: focuses on {model.FocusText}; threshold {model.Threshold:F3}");
        CollectionAssert.AreEquivalent(new[] { BodyPart.RightLeg }, model.Focus);

        var rng = new Random(33);
        var s = new Stage(930, -0.2f, 2.9f);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(Motions.Wave().Vary(rng), 0.4)); // arms only: not a kick
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.8));
        Assert.AreEqual(0, w.Triggers().Count);

        var kickWhileReaching = new Motion(); // a kick with the arms doing something unrelated
        var reach = new Vector3(0.10f, -0.25f, 0.40f);
        foreach (var k in Motions.Kick().Keys) kickWhileReaching.Keys.Add(k with { Right = k.T == 0 ? SyntheticBody.RestRight : reach });
        w.Feed(s.Perform(kickWhileReaching, 0.5));
        Assert.AreEqual(1, w.Triggers().Count);
    }

    [TestMethod]
    public void ATakeThatDoesNotMatchTheOthersIsLeftOut()
    {
        var takes = Demos(() => Motions.HeadphoneThrow(), 5, 1100);
        var half = new Motion(); // one take was cut short: just the hands going up to the ears
        foreach (var k in Motions.HeadphoneThrow().Keys.Take(2)) half.Keys.Add(k);
        var cutShort = new Stage(1190).Demonstrate(half);
        takes.Insert(2, cutShort);

        using var w = new World();
        var g = w.AddGesture("throw", takes);
        w.AddGestureRule(g, "THROW");
        w.Start();

        var model = w.Engine.Models[0];
        Console.WriteLine("agreement with nearest other take: " + string.Join(", ", takes.Select(t => $"{model.Takes[t].Nearest:F2}{(model.Takes[t].Used ? "" : " (left out)")}")));
        Assert.IsFalse(model.Takes[cutShort].Used);
        Assert.AreEqual(5, model.UsedCount);
        Assert.IsFalse(model.Inconsistent);
        Assert.IsTrue(model.BaseThreshold < 0.3f, "one bad take must not loosen the threshold");

        var s = new Stage(1195);
        w.Feed(s.Hold(1));
        w.Feed(s.Perform(half, 0.8)); // half the gesture is not the gesture
        w.Feed(s.Rest());
        w.Feed(s.Hold(0.6));
        Assert.AreEqual(0, w.Triggers().Count);
        w.Feed(s.Perform(Motions.HeadphoneThrow().Vary(new Random(4)), 0.5));
        Assert.AreEqual(1, w.Triggers().Count);
    }

    [TestMethod]
    public void AGestureWithAPauseInTheMiddleIsRecordedWhole()
    {
        Vector3 earR = new(-0.10f, 0.22f, 0.04f), earL = new(0.10f, 0.22f, 0.04f);
        Motion GrabPauseThrow() => new Motion()
            .Add(0.00, SyntheticBody.RestRight, SyntheticBody.RestLeft)
            .Add(0.55, earR, earL, HandPose.Closed, HandPose.Closed)
            .Add(1.15, earR, earL, HandPose.Closed, HandPose.Closed) // hands rest at the ears for 0.6 s
            .Add(1.50, new Vector3(0.05f, 0.08f, 0.50f), SyntheticBody.RestLeft);

        var rec = new GestureRecorder(GestureKind.Motion, 3, 1, new NullFeedback());
        var s = new Stage(1250);
        void Feed(List<BodyFrame> frames) => frames.ForEach(f => rec.Push(f, f.Time));
        Feed(s.Hold(2.0));
        for (int i = 0; i < 3; i++)
        {
            Feed(s.Perform(GrabPauseThrow().Vary(new Random(i), 0.1f, 0.02f), 1.3));
            Feed(s.Rest());
            Feed(s.Hold(1.4));
        }
        Assert.AreEqual(3, rec.Examples.Count);
        foreach (var e in rec.Examples)
        {
            Console.WriteLine($"take with a pause: recorded {e.Duration:F2} s");
            Assert.IsTrue(e.Duration > 1.3, "the pause at the ears must not end the take");
        }

        var def = new GestureDef();
        var data = new GestureData();
        data.Examples.AddRange(rec.Examples);
        var model = GestureTrainer.Build(def, data);
        Assert.AreEqual(3, model.UsedCount);
        Assert.IsFalse(model.Inconsistent);
    }

    [TestMethod]
    public void WorksSeatedWithHiddenLegsDriftingBodySizeAndUnreadableHands()
    {
        // What a real desk setup looks like to the sensor: hips and legs are guesses, the apparent torso length
        // changes from one take to the next, and hand open/closed is unknown most of the time.
        var rng = new Random(41);
        var takes = new List<GestureExample>();
        for (int i = 0; i < 5; i++)
        {
            int n = i;
            var stage = new Stage(1300 + i, 0.05f * i, 1.8f, 0f, 0, b => { b.LowerBodyHidden = true; b.HipHeight = 0.87f + 0.035f * n; b.UnknownHands = 0.7; });
            takes.Add(stage.Demonstrate(Motions.HeadphoneThrow().Vary(rng)));
        }

        using var w = new World();
        var g = w.AddGesture("throw", takes);
        w.AddGestureRule(g, "THROW");
        w.Start();

        var model = w.Engine.Models[0];
        Console.WriteLine($"seated: focuses on {model.FocusText}; threshold {model.Threshold:F3}; {model.UsedCount} of {model.ExampleCount} takes used");
        CollectionAssert.AreEquivalent(new[] { BodyPart.RightArm, BodyPart.LeftArm }, model.Focus, "guessed legs must never become part of a gesture");
        Assert.IsFalse(model.UsesGrip, "hand shape is ignored when the sensor mostly cannot see it");
        Assert.AreEqual(5, model.UsedCount);
        Assert.IsTrue(model.BaseThreshold < 0.3f, "a drifting body-size reading must not make the takes look different");

        var s = new Stage(1350, 0.1f, 1.8f, 0f, 0, b => { b.LowerBodyHidden = true; b.HipHeight = 1.0f; b.UnknownHands = 0.9; });
        w.Feed(s.Hold(1));
        foreach (var fidget in Motions.Fidgets())
        {
            w.Feed(s.Perform(fidget.Vary(rng)));
            w.Feed(s.Hold(0.5));
        }
        Assert.AreEqual(0, w.Triggers().Count, string.Join(" | ", w.Triggers()));
        w.Feed(s.Perform(Motions.HeadphoneThrow().Vary(rng), 0.5));
        Assert.AreEqual(1, w.Triggers().Count);
    }

    [TestMethod]
    public void MatcherToleratesSpeedChangesWithinLimits()
    {
        var weights = new float[FeatureExtractor.Slots.Length];
        weights[0] = weights[1] = 1; // right hand and right elbow
        var arm = Projection.From(weights);
        var teach = new Stage(90);
        var template = arm.ApplyAll(GestureTrainer.Featurize(teach.Demonstrate(Motions.Wave())));
        var t = new Template { Data = template, Frames = template.Length / arm.Width, Width = arm.Width };

        float At(double speed, Motion m)
        {
            var s = new Stage(91, 0.4f, 3.0f, -0.2f);
            var frames = s.Hold(0.5);
            frames.AddRange(s.Perform(Scale(m, speed), 0.1));
            return GestureTrainer.StreamDistance(arm.ApplyAll(GestureTrainer.Featurize(GestureExample.From(frames))), t);
        }

        float same = At(1.0, Motions.Wave()), slow = At(1.6, Motions.Wave()), fast = At(0.65, Motions.Wave());
        float other = At(1.0, Motions.RaiseBoth()), tooFast = At(0.3, Motions.Wave());
        Console.WriteLine($"same {same:F3}  slow {slow:F3}  fast {fast:F3}  different gesture {other:F3}  3x too fast {tooFast}");
        Assert.IsTrue(same < 0.12f && slow < 0.15f && fast < 0.15f);
        Assert.IsTrue(other > 0.4f);
        Assert.IsTrue(tooFast > 0.3f);
    }

    [TestMethod]
    public void RecognitionCostPerFrameIsNegligible()
    {
        // A heavy setup: 10 gestures, 8 examples each, all mirrored (160 templates).
        using var w = new World();
        var motions = new Func<Motion>[] { () => Motions.HeadphoneThrow(), Motions.Wave, Motions.RaiseBoth, Motions.PushForward };
        for (int i = 0; i < 10; i++)
            w.AddGesture("g" + i, Demos(motions[i % motions.Length], 8, 1000 + i * 20), g => { g.Mirror = true; g.Hands = HandsMode.Both; });
        var tv = w.AddTarget("TV", new Vector3(1.6f, 0.1f, 0.4f));
        w.AddPointRule(tv, ConfirmKind.Snap, "TV");
        w.Start();

        var s = new Stage(3);
        var frames = new List<BodyFrame>();
        var rng = new Random(2);
        while (frames.Count < 3000)
        {
            frames.AddRange(s.Perform(Motions.Fidgets()[rng.Next(6)].Vary(rng)));
            frames.AddRange(s.Hold(0.3));
        }
        var audio = Audio.Room(1.0 / 30, rng);

        w.Feed(frames.Take(300)); // warm up the JIT
        var sw = Stopwatch.StartNew();
        foreach (var f in frames)
        {
            w.Engine.OnAudio(audio, f.Time);
            w.Engine.OnBodyFrame(f, f.Time);
        }
        double micros = sw.Elapsed.TotalMicroseconds / frames.Count;
        Console.WriteLine($"BENCHMARK: {micros:F1} microseconds per frame with 160 templates = {micros / 33333 * 100:F3}% of the 33 ms between Kinect frames");
        Assert.IsTrue(micros < 3000, "recognition must stay far below the sensor's frame interval");
    }
}
