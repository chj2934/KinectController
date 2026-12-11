using KinectController.Core;
using KinectController.Core.Actions;

namespace KinectController.Tests;

[TestClass]
public class VoicemeeterButtonTests
{
    private static readonly string[] PotatoNames =
        { "Input 1", "Input 2", "Input 3", "Input 4", "Input 5", "Virtual input 1", "Virtual input 2", "Virtual input 3" };

    private static VoicemeeterRouting Potato(string? script) =>
        VoicemeeterRouting.FromScript(script, VoicemeeterRouting.PotatoStrips, VoicemeeterRouting.PotatoBuses);

    [TestMethod]
    public void AnActionWrittenByHandOpensAsButtons()
    {
        // The user's own "audio move" action, typed in the old script box.
        var r = Potato("Strip[5].A3 = 1\r\nStrip[6].A3 = 1\r\nStrip[7].A3 = 1");
        for (int strip = 0; strip < 8; strip++)
            for (int bus = 0; bus < 8; bus++)
                Assert.AreEqual(strip >= 5 && bus == 2 ? VmSwitch.On : VmSwitch.Leave, r.Route[strip, bus], $"Strip[{strip}] → {r.Buses[bus]}");
        Assert.AreEqual(0, r.Other.Count);
        Assert.IsFalse(r.Restart);
        Assert.AreEqual("Strip[5].A3=1\nStrip[6].A3=1\nStrip[7].A3=1", r.ToScript());
        Assert.AreEqual("Virtual inputs 1, 2, 3: A3 on", r.Describe(PotatoNames));
    }

    [TestMethod]
    public void OnOffFlipMuteAndRestartRoundTrip()
    {
        // Banana: 5 inputs, outputs A1-A3 and B1-B2. Things without a button are kept as they were written.
        var buses = new[] { "A1", "A2", "A3", "B1", "B2" };
        var r = VoicemeeterRouting.FromScript(
            "Strip[0].A1=toggle; Strip[0].Mute=0; strip[3].b2 = 1.0\nBus[2].Mute=1; Strip[1].Gain=-6; Command.Restart=1; Strip[9].A1=1; Strip[2].A4=1", 5, buses);
        Assert.AreEqual(VmSwitch.Flip, r.Route[0, 0]);
        Assert.AreEqual(VmSwitch.Off, r.StripMute[0]);
        Assert.AreEqual(VmSwitch.On, r.Route[3, 4], "names are not case sensitive, 1.0 is on");
        Assert.AreEqual(VmSwitch.On, r.BusMute[2]);
        Assert.IsTrue(r.Restart);
        CollectionAssert.AreEqual(new[] { ("Strip[1].Gain", "-6"), ("Strip[9].A1", "1"), ("Strip[2].A4", "1") }, r.Other.ToArray(),
            "a gain, an input that does not exist and an output that does not exist are kept as written");

        string script = r.ToScript();
        StringAssert.EndsWith(script, "Command.Restart=1", "the restart comes after everything else");
        var again = VoicemeeterRouting.FromScript(script, 5, buses);
        Assert.AreEqual(script, again.ToScript());
        Assert.AreEqual("Input 1: A1 flipped, mute off; Input 4: B2 on; output mute A3 on; 3 other settings; restart audio engine",
            r.Describe(new[] { "Input 1", "Input 2", "Input 3", "Input 4", "Input 5" }));

        r.ClearButtons();
        Assert.IsFalse(r.IsEmpty, "clearing the buttons leaves the restart and the other settings");
        r.Restart = false;
        r.Other.Clear();
        Assert.IsTrue(r.IsEmpty);
        Assert.AreEqual("", r.ToScript());
    }

    [TestMethod]
    public void FillingInFromVoicemeeterSetsEveryButton()
    {
        var api = new Api { Values = { ["Strip[5].A3"] = 1, ["Strip[5].A1"] = 0, ["Bus[1].Mute"] = 1 } };
        using var vm = new VoicemeeterClient(api);
        var r = Potato("Strip[5].A3=1");
        r.Restart = true;
        r.CopyButtonsFrom(Potato(vm.Snapshot()));
        Assert.AreEqual(VmSwitch.On, r.Route[5, 2]);
        Assert.AreEqual(VmSwitch.Off, r.Route[5, 0]);
        Assert.AreEqual(VmSwitch.On, r.BusMute[1]);
        Assert.AreEqual(VmSwitch.Off, r.StripMute[0]);
        Assert.IsTrue(r.Route.Cast<VmSwitch>().All(s => s != VmSwitch.Leave), "every input and output is spelled out");
        Assert.IsTrue(r.Restart, "filling in the buttons leaves the restart switch alone");
    }

    [TestMethod]
    public void FlipsAndTheRestartReachVoicemeeter()
    {
        var api = new Api { Values = { ["Strip[5].A1"] = 1, ["Strip[6].A1"] = 0 } };
        using var vm = new VoicemeeterClient(api);
        var r = Potato(null);
        r.Route[5, 0] = VmSwitch.Flip;
        r.Route[6, 0] = VmSwitch.Flip;
        r.Restart = true;
        vm.RunScript(r.ToScript());
        Assert.AreEqual("Strip[5].A1=0;Strip[6].A1=1;Command.Restart=1;", api.Scripts.Single());

        var action = new ActionDef { Kind = ActionKind.Voicemeeter, Script = r.ToScript(), Summary = r.Describe(PotatoNames) };
        Assert.AreEqual("Voicemeeter: Virtual inputs 1, 2: A1 flipped; restart audio engine", action.Describe());
        Assert.AreEqual("Voicemeeter: Strip[5].A1=1", new ActionDef { Kind = ActionKind.Voicemeeter, Script = "Strip[5].A1=1" }.Describe(),
            "an action never opened with the buttons still describes itself");
    }

    [TestMethod]
    public void AFlipAfterAChangeGoesTheRightWay()
    {
        // Voicemeeter's API hands out values that lag behind a change until it is asked twice.
        var api = new MediaControlTests.LaggingVoicemeeter();
        api.Set("Strip[5].A3", 0);
        using var vm = new VoicemeeterClient(api);
        vm.RunScript("Strip[5].A3=1");
        vm.RunScript("Strip[5].A3=toggle");
        Assert.AreEqual(0f, api.Live("Strip[5].A3"), "it was just switched on, so flipping it switches it off");
    }

    private sealed class Api : IVoicemeeterApi
    {
        public Dictionary<string, float> Values { get; } = new();
        public readonly List<string> Scripts = new();
        public int Login() => 0;
        public int Logout() => 0;
        public int GetVoicemeeterType(out int type) { type = 3; return 0; }
        public int IsParametersDirty() => 0;
        public int GetFloat(string name, out float value) { value = Values.GetValueOrDefault(name); return 0; }
        public int GetString(string name, out string value) { value = ""; return 0; }

        public int SetParameters(string script)
        {
            Scripts.Add(script);
            return 0;
        }
    }
}
