using System.Text.RegularExpressions;

namespace KinectController.Core.Actions;

/// <summary>
/// Several volumes moved as one, such as all of Voicemeeter's virtual inputs. Each moves by the same amount from
/// its own level, so the balance between them stays as it was. The loudest leads: the group reads at its level,
/// and it is the one that stops the group at the top. At the bottom every fader ends up silent.
/// </summary>
public sealed class VolumeGroup : IVolumeControl, IDisposable
{
    private readonly IVolumeControl[] _members;
    private float[] _start = Array.Empty<float>();
    private int _lead;

    public VolumeGroup(IEnumerable<IVolumeControl> members, string name)
    {
        _members = members.ToArray();
        if (_members.Length == 0) throw new ArgumentException("A volume group needs at least one member.", nameof(members));
        Name = name;
    }

    public string Name { get; }
    public IReadOnlyList<IVolumeControl> Members => _members;

    /// <summary>Takes every member's level as the starting point for the moves that follow.</summary>
    public float Read()
    {
        var start = new float[_members.Length];
        for (int i = 0; i < _members.Length; i++) start[i] = _members[i].Read();
        _start = start;
        _lead = Array.IndexOf(start, start.Max());
        return start[_lead];
    }

    public void Write(float level)
    {
        if (_start.Length == 0) Read();
        float change = level - _start[_lead];
        for (int i = 0; i < _members.Length; i++)
            _members[i].Write(Math.Clamp(_start[i] + change, 0f, Math.Max(1f, _start[i]))); // never past where it began if that was over the top
    }

    public string Format(float level) => _members[_lead].Format(level);

    public void Dispose()
    {
        foreach (var m in _members) (m as IDisposable)?.Dispose();
    }

    /// <summary>The volumes the hand slider's settings choose, one control each (unknown entries are skipped).</summary>
    public static List<IVolumeControl> Chosen(SliderSettings s, VoicemeeterClient voicemeeter)
    {
        var list = new List<IVolumeControl>();
        foreach (var c in s.Volumes.DistinctBy(c => c.Id))
        {
            if (c.Id == VolumeChannel.Windows) list.Add(new WindowsVolume());
            else if (VoicemeeterVolume.IsChannel(c.Id)) list.Add(new VoicemeeterVolume(voicemeeter, c.Id, c.Name));
        }
        return list;
    }

    /// <summary>What the hand slider turns up and down: one volume, a group, or null when nothing is chosen.</summary>
    public static IVolumeControl? For(SliderSettings s, VoicemeeterClient voicemeeter)
    {
        var members = Chosen(s, voicemeeter);
        return members.Count switch
        {
            0 => null,
            1 => members[0],
            _ => new VolumeGroup(members, NameOf(s.Volumes.DistinctBy(c => c.Id).Where(c => c.Id == VolumeChannel.Windows || VoicemeeterVolume.IsChannel(c.Id)))),
        };
    }

    /// <summary>"Voicemeeter virtual inputs 1, 2, 3", "Windows volume and Voicemeeter A1, A2".</summary>
    public static string NameOf(IEnumerable<VolumeChannel> channels)
    {
        var parts = new List<string>();
        var list = channels.ToList();
        if (list.Any(c => c.Id == VolumeChannel.Windows)) parts.Add("Windows volume");

        // Short names without what is plugged in: "Virtual input 1 (Voicemeeter Input)" -> "Virtual input 1".
        var faders = list.Where(c => c.Id != VolumeChannel.Windows)
            .Select(c => Regex.Replace(string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name, @"\s*\(.*\)\s*$", "")).ToList();
        if (faders.Count > 0)
        {
            // Numbered alike ("Virtual input 1", "Virtual input 2") reads better as "virtual inputs 1, 2".
            var numbered = faders.Select(f => Regex.Match(f, @"^(.*\S) (\d+)$")).ToList();
            bool alike = faders.Count > 1 && numbered.All(m => m.Success) && numbered.Select(m => m.Groups[1].Value).Distinct().Count() == 1;
            parts.Add("Voicemeeter " + (alike
                ? numbered[0].Groups[1].Value.ToLowerInvariant() + "s " + string.Join(", ", numbered.Select(m => m.Groups[2].Value))
                : string.Join(", ", faders)));
        }
        return string.Join(" and ", parts);
    }
}
