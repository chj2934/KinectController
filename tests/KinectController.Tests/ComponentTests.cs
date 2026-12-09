using System.Net;
using System.Numerics;
using System.Text;
using KinectController.Core;
using KinectController.Core.Actions;
using KinectController.Core.Recognition;

namespace KinectController.Tests;

[TestClass]
public class SnapDetectorTests
{
    private static List<SnapEvent> Run(float[] audio, SnapSettings? settings = null)
    {
        var det = new SnapDetector { Settings = settings ?? new SnapSettings() };
        var events = new List<SnapEvent>();
        for (int i = 0; i < audio.Length; i += 256)
        {
            int n = Math.Min(256, audio.Length - i);
            det.Process(audio.AsSpan(i, n), (i + n) / 16000.0, events);
        }
        return events;
    }

    [TestMethod]
    public void HearsEachSnapOnceAndTimesItCorrectly()
    {
        var audio = Audio.Room(3, new Random(1));
        Audio.AddSnap(audio, 1.0);
        Audio.AddSnap(audio, 1.6, 0.12f);
        Audio.AddSnap(audio, 2.4, 0.4f);
        var events = Run(audio);
        foreach (var e in events) Console.WriteLine($"snap at {e.Time:F3} s, peak {e.PeakDb:F1} dB, {e.HfRatio:P0} of energy above 2 kHz");
        Assert.AreEqual(3, events.Count);
        Assert.IsTrue(Math.Abs(events[0].Time - 1.0) < 0.03 && Math.Abs(events[1].Time - 1.6) < 0.03 && Math.Abs(events[2].Time - 2.4) < 0.03);
    }

    [TestMethod]
    public void IgnoresSoundsThatAreNotClicks()
    {
        var audio = Audio.Room(6, new Random(2));
        Audio.AddSustained(audio, 0.8, 0.5, 3000);       // a whistle starting abruptly
        Audio.AddThump(audio, 2.0);                       // something heavy put down
        Audio.AddSustained(audio, 3.0, 0.8, 220, 0.3f);   // a low hum
        var rng = new Random(5);                          // a burst of hiss, like a held "sss"
        for (int i = (int)(4.5 * 16000); i < (int)(4.9 * 16000); i++) audio[i] += (float)(rng.NextDouble() * 2 - 1) * 0.15f;
        var events = Run(audio);
        Assert.AreEqual(0, events.Count, string.Join(", ", events.Select(e => e.Time.ToString("F2"))));
    }

    [TestMethod]
    public void QuietClicksBelowTheCalibratedLevelAreIgnored()
    {
        var audio = Audio.Room(3, new Random(3));
        Audio.AddSnap(audio, 1.0, 0.3f);
        Audio.AddSnap(audio, 2.0, 0.02f); // e.g. a key click across the room
        var loud = Run(audio);
        double level = SnapDetector.CalibratedMinLevel(new[] { loud[0] });
        var events = Run(audio, new SnapSettings { MinLevelDb = level });
        Assert.AreEqual(1, events.Count);
        Assert.IsTrue(Math.Abs(events[0].Time - 1.0) < 0.03);
    }

    [TestMethod]
    public void StillHearsASnapOverSteadyBackgroundNoise()
    {
        var audio = Audio.Room(3, new Random(4), 0.01f); // a fan running
        Audio.AddSnap(audio, 1.5, 0.3f);
        Assert.AreEqual(1, Run(audio).Count);
    }
}

[TestClass]
public class GeometryTests
{
    [TestMethod]
    public void RaysFromDifferentSpotsLocateATarget()
    {
        var target = new Vector3(1.2f, 0.4f, 0.5f);
        var rng = new Random(1);
        var rays = new List<Ray>();
        foreach (var o in new[] { new Vector3(-0.5f, 0.3f, 2.5f), new Vector3(0.8f, 0.4f, 3.2f), new Vector3(0.1f, 0.2f, 1.8f) })
        {
            var jitter = new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) * 0.04f;
            rays.Add(new Ray(o, Vector3.Normalize(target + jitter - o)));
        }
        Assert.IsTrue(Geo.IntersectRays(rays, out var p, out var rms));
        Assert.IsTrue((p - target).Length() < 0.08f, $"off by {(p - target).Length():F3} m");
        Assert.IsTrue(rms < 0.05f);
    }

    [TestMethod]
    public void ParallelRaysAreRejectedRatherThanGuessed()
    {
        var rays = new List<Ray> { new(new Vector3(0, 0, 2), Vector3.UnitX), new(new Vector3(0, 0.01f, 2), Vector3.UnitX) };
        Assert.IsFalse(Geo.IntersectRays(rays, out _, out _));

        // A single sample still places the target, at the assumed distance along the ray.
        var def = new TargetDef { AssumedDistance = 2 };
        def.Samples.Add(new PointSample { Head = new[] { 0f, 0.6f, 2f }, Shoulder = new[] { 0.2f, 0.4f, 2f }, Elbow = new[] { 0.3f, 0.4f, 1.8f }, Hand = new[] { 0f, 0.6f, 1.5f } });
        var t = TargetRuntime.Solve(def, RayModel.HeadHand);
        Assert.IsTrue(t.Placed && !t.Triangulated);
        Assert.IsTrue((t.Position - new Vector3(0, 0.6f, 0)).Length() < 1e-3f);
    }

    [TestMethod]
    public void OneMisaimedSampleIsLeftOutRatherThanSpoilingTheTarget()
    {
        var target = new Vector3(1.6f, 0.1f, 0.4f);
        PointSample From(Vector3 head, Vector3 aimedAt)
        {
            var hand = head + Vector3.Normalize(aimedAt - head) * 0.6f;
            return new PointSample { Head = PointSample.A(head), Shoulder = PointSample.A(head + new Vector3(0.2f, -0.2f, 0)), Elbow = PointSample.A(hand), Hand = PointSample.A(hand) };
        }

        var def = new TargetDef();
        def.Samples.Add(From(new Vector3(-0.6f, 0.6f, 2.2f), target));
        def.Samples.Add(From(new Vector3(0.7f, 0.6f, 3.0f), target));
        def.Samples.Add(From(new Vector3(0.2f, 0.6f, 2.6f), new Vector3(-1.5f, -0.2f, 1.5f))); // pointed at something else by mistake

        var t = TargetRuntime.Solve(def, RayModel.HeadHand);
        Assert.IsTrue(t.Triangulated);
        Assert.AreEqual(2, t.OutlierIndex);
        Assert.IsTrue((t.Position - target).Length() < 0.05f, $"off by {(t.Position - target).Length():F2} m");

        // With only the two that disagree, there is nothing to vote with: say so and keep the first.
        def.Samples.RemoveAt(0);
        t = TargetRuntime.Solve(def, RayModel.HeadHand);
        Assert.IsTrue(t.Placed && !t.Triangulated && t.Diverging);
    }

    [TestMethod]
    public void TiltedSensorIsLevelled()
    {
        // Sensor pitched up 15 degrees: in camera space "up" leans towards +Z.
        float a = 15f * MathF.PI / 180f;
        var xf = new WorldTransform();
        for (int i = 0; i < 5; i++) xf.UpdateFloor(0, MathF.Cos(a), MathF.Sin(a), 0.8f);

        var up = xf.ToWorld(new Vector3(0, MathF.Cos(a), MathF.Sin(a)));
        Assert.IsTrue((up - Vector3.UnitY).Length() < 1e-4f);
        Assert.AreEqual(0.8f, xf.SensorHeight, 1e-3f);

        // A point straight along the lens axis is really above the horizon by the tilt angle.
        var p = xf.ToWorld(new Vector3(0, 0, 2));
        Assert.AreEqual(2f * MathF.Sin(a), p.Y, 1e-3f);
        Assert.AreEqual(2f, p.Length(), 1e-3f);
        Assert.AreEqual(0f, p.X, 1e-4f);
    }
}

[TestClass]
public class StorageTests
{
    [TestMethod]
    public void ConfigurationAndExamplesSurviveASaveAndReload()
    {
        using var w = new World();
        var stage = new Stage(1);
        var g = w.AddGesture("wave", new[] { stage.Demonstrate(Core.Simulation.Motions.Wave()) }, d => { d.Mirror = true; d.Sensitivity = 1.2; });
        var t = w.AddTarget("Lamp", new Vector3(-1.5f, -0.2f, 1.5f));
        w.AddPointRule(t, ConfirmKind.Snap, "X");
        w.Store.Config.Rules[0].Actions.Add(new ActionDef { Kind = ActionKind.Hue, HueCommand = HueCommand.Toggle, HueType = "light", HueId = "abc", HueName = "Lamp" });
        w.Store.Config.Settings.Hue.AppKey = Secret.Protect("my-key");
        w.Store.Save();
        w.Store.SaveData(g.Id);

        var again = new ConfigStore(w.Store.Folder);
        again.Load();
        Assert.AreEqual("wave", again.Config.Gestures[0].Name);
        Assert.IsTrue(again.Config.Gestures[0].Mirror);
        Assert.AreEqual(2, again.Config.Targets[0].Samples.Count);
        Assert.AreEqual(ConfirmKind.Snap, again.Config.Rules[0].Confirm);
        Assert.AreEqual("abc", again.Config.Rules[0].Actions[1].HueId);
        Assert.AreEqual(1, again.Data(g.Id).Examples.Count);
        Assert.AreEqual(w.Store.Data(g.Id).Examples[0].FrameCount, again.Data(g.Id).Examples[0].FrameCount);

        string stored = again.Config.Settings.Hue.AppKey!;
        Assert.IsFalse(stored.Contains("my-key"), "the Hue key must not be stored in plain text");
        Assert.AreEqual("my-key", Secret.Unprotect(stored));
    }
}

[TestClass]
public class VoicemeeterTests
{
    private sealed class FakeApi : IVoicemeeterApi
    {
        public readonly Dictionary<string, float> Values = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Scripts = new();
        public int Type = 3;
        public int Login() => 0;
        public int Logout() => 0;
        public int GetVoicemeeterType(out int type) { type = Type; return Type > 0 ? 0 : -1; }
        public int IsParametersDirty() => 0;
        public int GetFloat(string name, out float value) => Values.TryGetValue(name, out value) ? 0 : -3;
        public int GetString(string name, out string value) { value = name.Contains("device") ? "dev:" + name : ""; return 0; }
        public int SetParameters(string script) { Scripts.Add(script); return 0; }
    }

    [TestMethod]
    public void ScriptsAreParsedAndToggleFlipsTheCurrentValue()
    {
        var api = new FakeApi();
        api.Values["Bus[0].Mute"] = 1;
        api.Values["Strip[5].A2"] = 0;
        using var vm = new VoicemeeterClient(api);

        vm.RunScript("# send the PC audio to the TV\nStrip[5].A1=0; Strip[5].A2 = 1\nBus[0].Mute=toggle;\nStrip[5].A2=toggle");
        Assert.AreEqual("Strip[5].A1=0;Strip[5].A2=1;Bus[0].Mute=0;Strip[5].A2=1;", api.Scripts[0]);

        Assert.ThrowsException<VoicemeeterException>(() => vm.RunScript("nonsense"));
        Assert.ThrowsException<VoicemeeterException>(() => vm.RunScript("Bus[9].Nope=toggle"));
        Assert.ThrowsException<VoicemeeterException>(() => vm.RunScript("  \n# only a comment"));
    }

    [TestMethod]
    public void SnapshotCapturesRoutingForTheInstalledEdition()
    {
        var api = new FakeApi { Type = 2 }; // Banana: 5 strips, buses A1-A3 + B1-B2
        api.Values["Strip[3].A2"] = 1;
        api.Values["Bus[0].Mute"] = 1;
        using var vm = new VoicemeeterClient(api);
        string script = vm.Snapshot();
        var parsed = VoicemeeterClient.Parse(script);
        Assert.AreEqual(5 * 6 + 5, parsed.Count);
        Assert.IsTrue(parsed.Contains(("Strip[3].A2", "1")));
        Assert.IsTrue(parsed.Contains(("Strip[3].A1", "0")));
        Assert.IsTrue(parsed.Contains(("Bus[0].Mute", "1")));
        Assert.AreEqual("Voicemeeter Banana", vm.GetInfo().Edition);

        api.Type = 0;
        Assert.ThrowsException<VoicemeeterException>(() => vm.Snapshot());
    }
}

[TestClass]
public class HueTests
{
    private sealed class FakeBridge : HttpMessageHandler
    {
        public bool LampOn;
        public readonly List<string> Calls = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add($"{request.Method} {path} {body}".Trim());

            if (path == "/api") return Json("[{\"success\":{\"username\":\"KEY123\",\"clientkey\":\"x\"}}]");
            if (!request.Headers.TryGetValues("hue-application-key", out var key) || key.First() != "KEY123")
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"errors\":[{\"description\":\"unauthorized\"}],\"data\":[]}") };

            string light = "{\"id\":\"L1\",\"metadata\":{\"name\":\"Desk lamp\"},\"on\":{\"on\":" + (LampOn ? "true" : "false") + "},\"dimming\":{\"brightness\":40.0}}";
            if (request.Method == HttpMethod.Put)
            {
                if (path.EndsWith("/light/L1")) LampOn = body.Contains("\"on\":{\"on\":true}");
                return Json("{\"errors\":[],\"data\":[{\"rid\":\"x\"}]}");
            }
            return path switch
            {
                "/clip/v2/resource/light" or "/clip/v2/resource/light/L1" => Json("{\"errors\":[],\"data\":[" + light + "]}"),
                "/clip/v2/resource/grouped_light" => Json("{\"errors\":[],\"data\":[{\"id\":\"G1\",\"on\":{\"on\":true},\"owner\":{\"rid\":\"R1\",\"rtype\":\"room\"}},{\"id\":\"G0\",\"on\":{\"on\":true},\"owner\":{\"rid\":\"H\",\"rtype\":\"bridge_home\"}}]}"),
                "/clip/v2/resource/room" => Json("{\"errors\":[],\"data\":[{\"id\":\"R1\",\"metadata\":{\"name\":\"Bedroom\"},\"services\":[{\"rid\":\"G1\",\"rtype\":\"grouped_light\"}]}]}"),
                "/clip/v2/resource/scene" => Json("{\"errors\":[],\"data\":[{\"id\":\"S1\",\"metadata\":{\"name\":\"Relax\"},\"group\":{\"rid\":\"R1\",\"rtype\":\"room\"}}]}"),
                _ => Json("{\"errors\":[],\"data\":[]}"),
            };
        }

        private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
    }

    [TestMethod]
    public async Task PairsListsAndTogglesAgainstTheBridgeApi()
    {
        var bridge = new FakeBridge();
        using var hue = new HueClient(bridge) { BridgeIp = "10.0.0.2" };
        hue.AppKey = await hue.PairAsync("10.0.0.2");
        Assert.AreEqual("KEY123", hue.AppKey);

        var things = await hue.ListAsync();
        CollectionAssert.AreEquivalent(
            new[] { "light:Desk lamp", "grouped_light:Bedroom (room)", "grouped_light:All lights", "scene:Relax – Bedroom" },
            things.Select(t => $"{t.Type}:{t.Name}").ToArray());

        var toggle = new ActionDef { Kind = ActionKind.Hue, HueCommand = HueCommand.Toggle, HueType = "light", HueId = "L1", HueName = "Desk lamp" };
        Assert.AreEqual("Hue: “Desk lamp” on", await hue.ExecuteAsync(toggle));
        Assert.IsTrue(bridge.LampOn);
        Assert.AreEqual("Hue: “Desk lamp” off", await hue.ExecuteAsync(toggle));
        Assert.IsFalse(bridge.LampOn);

        await hue.ExecuteAsync(new ActionDef { Kind = ActionKind.Hue, HueCommand = HueCommand.On, HueType = "light", HueId = "L1", Brightness = 80 });
        StringAssert.Contains(bridge.Calls[^1], "\"brightness\":80");

        await hue.ExecuteAsync(new ActionDef { Kind = ActionKind.Hue, HueCommand = HueCommand.Scene, HueType = "scene", HueId = "S1", HueName = "Relax" });
        StringAssert.Contains(bridge.Calls[^1], "PUT /clip/v2/resource/scene/S1 {\"recall\":{\"action\":\"active\"}}");

        hue.AppKey = "stale";
        var ex = await Assert.ThrowsExceptionAsync<HueException>(() => hue.ExecuteAsync(toggle));
        StringAssert.Contains(ex.Message, "Pair again");
    }
}

[TestClass]
public class KeyTests
{
    [TestMethod]
    public void KeyNamesAreParsed()
    {
        CollectionAssert.AreEqual(new ushort[] { 0x11, 0x12, 0x4D }, KeySender.Parse("Ctrl+Alt+M"));
        CollectionAssert.AreEqual(new ushort[] { 0xB3 }, KeySender.Parse("MediaPlayPause"));
        CollectionAssert.AreEqual(new ushort[] { 0x10, 0x7B }, KeySender.Parse("shift + F12"));
        Assert.ThrowsException<FormatException>(() => KeySender.Parse("Ctrl+Banana"));
    }
}
