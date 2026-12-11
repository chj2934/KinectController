using System.Text.RegularExpressions;
using KinectController.Core.Actions;
using Windows.Media.Control;

namespace KinectController.Services;

/// <summary>
/// Whatever Windows' media controls are showing (the panel that pops up with the volume keys): Spotify, a browser
/// playing YouTube, the Media Player app and so on. Only reads what is playing and moves its position.
/// </summary>
public sealed class WindowsMediaPlayer : IMediaPlayer
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    private async Task<GlobalSystemMediaTransportControlsSession?> SessionAsync()
    {
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        return _manager.GetCurrentSession();
    }

    public async Task<MediaNow?> NowAsync()
    {
        var session = await SessionAsync();
        if (session == null) return null;
        var info = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();

        string title = "";
        try
        {
            title = (await session.TryGetMediaPropertiesAsync())?.Title ?? "";
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // some players do not share what they are playing
        }

        bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var end = timeline.EndTime > TimeSpan.Zero ? timeline.EndTime : timeline.MaxSeekTime;
        var position = timeline.Position;
        if (playing)
        {
            // The position is as of the player's last report; it has played on since.
            var since = DateTimeOffset.Now - timeline.LastUpdatedTime;
            if (since > TimeSpan.Zero && since < TimeSpan.FromHours(6)) position += since * (info.PlaybackRate ?? 1.0);
        }
        if (end > TimeSpan.Zero && position > end) position = end;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;

        bool canSeek = info.Controls.IsPlaybackPositionEnabled && end > TimeSpan.Zero;
        return new MediaNow(AppName(session.SourceAppUserModelId), title, playing, canSeek, position, end);
    }

    public async Task<bool> SeekAsync(TimeSpan position)
    {
        var session = await SessionAsync();
        return session != null && await session.TryChangePlaybackPositionAsync(position.Ticks);
    }

    /// <summary>"SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" → "Spotify", "msedge.exe" → "Edge".</summary>
    internal static string AppName(string id)
    {
        string s = id ?? "";
        int bang = s.LastIndexOf('!');
        if (bang >= 0) s = s[(bang + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        int dot = s.LastIndexOf('.');
        if (dot >= 0 && dot < s.Length - 1) s = s[(dot + 1)..];
        if (Regex.IsMatch(s, "^[0-9A-F]{16}$")) return "Firefox"; // Firefox registers under a hash of its install folder
        return s.ToLowerInvariant() switch
        {
            "" => "The player",
            "msedge" => "Edge",
            "chrome" => "Chrome",
            "zunemusic" or "zunevideo" => "Media Player",
            _ => char.ToUpperInvariant(s[0]) + s[1..],
        };
    }
}
