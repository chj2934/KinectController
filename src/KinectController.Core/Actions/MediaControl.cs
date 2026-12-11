using KinectController.Core.Recognition;

namespace KinectController.Core.Actions;

/// <summary>A volume the hand slider can move: Windows' own, or a Voicemeeter fader.</summary>
public interface IVolumeControl
{
    /// <summary>What is being turned up and down, e.g. "Speakers (Realtek Audio)".</summary>
    string Name { get; }
    /// <summary>The current level, 0 to 1 (a Voicemeeter fader pushed past 0 dB reads above 1).</summary>
    float Read();
    void Write(float level);
    string Format(float level);
}

/// <summary>What is playing, as Windows' media controls report it. Position is as of the moment it was read.</summary>
public sealed record MediaNow(string App, string Title, bool Playing, bool CanSeek, TimeSpan Position, TimeSpan Duration);

/// <summary>Whatever app is playing music or video right now.</summary>
public interface IMediaPlayer
{
    /// <summary>The current track, or null when nothing is playing.</summary>
    Task<MediaNow?> NowAsync();
    Task<bool> SeekAsync(TimeSpan position);
}

/// <summary>What the slider is doing, for the on-screen level. Replaced wholesale; never mutated.</summary>
public sealed record SliderFeedback
{
    public bool Holding { get; init; }
    /// <summary>Clock time the hand let go.</summary>
    public double EndedAt { get; init; } = double.NegativeInfinity;
    public SliderAxis Axis { get; init; }
    public string? VolumeName { get; init; }
    /// <summary>0 to 1, for a bar.</summary>
    public float? Volume { get; init; }
    public string? VolumeText { get; init; }
    public MediaNow? Media { get; init; }
    /// <summary>Where the track is (or is being moved to) as of <see cref="PublishedAt"/>.</summary>
    public TimeSpan Position { get; init; }
    /// <summary>How far the hand has moved the track since taking hold.</summary>
    public TimeSpan Moved { get; init; }
    /// <summary>Clock time this was put together; a playing track has moved on since.</summary>
    public double PublishedAt { get; init; }
    public string? Problem { get; init; }
}

/// <summary>
/// Turns hand slider movements into volume changes and jumps through the track. Works on its own background loop:
/// the sensor thread only leaves the latest request and moves on, so a slow sound driver or media app can never
/// hold up recognition. Volume follows the hand continuously; seeking is limited to a few jumps a second, which
/// players cope with far better than a jump every frame.
/// </summary>
public sealed class MediaControl : ISliderOutput, IDisposable
{
    private const double SeekEvery = 0.25, MinSeekStep = 0.75, FinalSeekStep = 0.25;
    private const float MinVolumeStep = 0.004f;

    private readonly Func<SliderSettings> _settings;
    private readonly Func<SliderSettings, IVolumeControl?> _volumeFor;
    private readonly IMediaPlayer? _player;
    private readonly Func<double> _clock;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    // Requests from the sensor thread.
    private int _begun, _ended;
    private SliderAxis _axis;
    private double _offset;

    // The worker's view of the current hold.
    private int _session;
    private bool _open;
    private IVolumeControl? _volume;
    private float _volumeStart, _volumeMax;
    private float? _volumeSet;
    private string? _volumeProblem, _scrubProblem;
    private MediaNow? _media;
    private TimeSpan _mediaStart;
    private double _base, _baseTime, _seekedOffset, _nextSeek, _mediaReadAt;
    private bool _seekWaiting;
    private SliderAxis _usedAxis;
    private volatile SliderFeedback _feedback = new();

    /// <summary>Raised on the worker when a hand takes hold, so the on-screen level can appear.</summary>
    public event Action? Began;
    /// <summary>A line for the activity list: what a hold did, or why it could not.</summary>
    public event Action<LogKind, string>? Report;

    public SliderFeedback Feedback => _feedback;

    public MediaControl(Func<SliderSettings> settings, Func<SliderSettings, IVolumeControl?> volumeFor, IMediaPlayer? player, Func<double>? clock = null)
    {
        _settings = settings;
        _volumeFor = volumeFor;
        _player = player;
        _clock = clock ?? (() => Clock.Now);
        _loop = Task.Run(RunAsync);
    }

    public void Begin()
    {
        lock (_gate)
        {
            _begun++;
            _axis = SliderAxis.None;
            _offset = 0;
        }
        _wake.Release();
    }

    public void Move(SliderAxis axis, double offset)
    {
        lock (_gate)
        {
            _axis = axis;
            _offset = offset;
        }
        _wake.Release();
    }

    public void End()
    {
        lock (_gate) _ended = _begun;
        _wake.Release();
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            // Sleep until there is something new, or until a seek that had to wait its turn is due.
            int wait = _open && _seekWaiting ? Math.Max(10, (int)((_nextSeek - _clock()) * 1000)) : Timeout.Infinite;
            try
            {
                await _wake.WaitAsync(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            while (_wake.CurrentCount > 0) _wake.Wait(0); // several requests may have piled up; only the latest matters

            int begun, ended;
            SliderAxis axis;
            double offset;
            lock (_gate) { begun = _begun; ended = _ended; axis = _axis; offset = _offset; }

            try
            {
                if (begun != _session)
                {
                    if (_open) Finish(); // a new hold before the last one was wrapped up
                    _session = begun;
                    await StartAsync().ConfigureAwait(false);
                }
                if (!_open) continue;
                if (axis != SliderAxis.None) _usedAxis = axis;
                if (axis == SliderAxis.Volume) SetVolume(offset);
                else if (axis == SliderAxis.Scrub) await ScrubAsync(offset, ended == _session).ConfigureAwait(false);
                if (ended == _session) Finish();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Never let one bad call stop the loop; say what went wrong once, at the end of the hold.
                if (axis == SliderAxis.Scrub) _scrubProblem ??= "Could not move through the track: " + e.Message;
                else _volumeProblem ??= "Could not change the volume: " + e.Message;
                if (ended == _session && _open) Finish();
            }
        }
    }

    private async Task StartAsync()
    {
        var s = _settings();
        _open = true;
        _usedAxis = SliderAxis.None;
        _volume = null;
        _volumeSet = null;
        _volumeProblem = _scrubProblem = null;
        _media = null;
        _seekedOffset = 0;
        _nextSeek = 0;
        _seekWaiting = false;

        if (s.Volume)
        {
            try
            {
                _volume = _volumeFor(s) ?? throw new InvalidOperationException("nothing is ticked to turn up and down on the Audio screen.");
                _volumeStart = _volume.Read();
                _volumeMax = Math.Max(1f, _volumeStart); // never push a fader that was already past 0 dB any further
            }
            catch (Exception e)
            {
                _volumeProblem = "Could not read the volume: " + e.Message;
                (_volume as IDisposable)?.Dispose();
                _volume = null;
            }
        }
        Publish(SliderAxis.None, 0);
        Began?.Invoke();

        if (s.Scrub)
        {
            if (_player == null) _scrubProblem = "Moving through tracks is not available here.";
            else
            {
                try
                {
                    _media = await _player.NowAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _scrubProblem = "Could not see what is playing: " + e.Message;
                }
                if (_media == null) _scrubProblem ??= "Nothing is playing.";
                else if (!_media.CanSeek) _scrubProblem = $"{_media.App} does not let other apps move through what it is playing.";
                if (_media != null)
                {
                    _mediaStart = _media.Position;
                    _base = _media.Position.TotalSeconds;
                    _baseTime = _mediaReadAt = _clock();
                }
            }
        }
        Publish(SliderAxis.None, 0);
    }

    private void SetVolume(double offset)
    {
        if (_volume == null) return;
        float level = Math.Clamp(_volumeStart + (float)offset, 0f, _volumeMax);
        // Skip changes too small to hear, but always land exactly on silent and on full.
        if (_volumeSet is float last && (level == last || (MathF.Abs(level - last) < MinVolumeStep && level > 0f && level < _volumeMax))) return;
        _volume.Write(level);
        _volumeSet = level;
        Publish(SliderAxis.Volume, offset);
    }

    /// <summary>Where the track is now: the last place we put it, plus however long it has played since.</summary>
    private double Estimate(double now) => _base + (_media is { Playing: true } ? now - _baseTime : 0);

    private async Task ScrubAsync(double offset, bool last)
    {
        if (_media == null || !_media.CanSeek || _player == null)
        {
            Publish(SliderAxis.Scrub, offset);
            return;
        }
        double now = _clock(), step = offset - _seekedOffset;
        bool worth = Math.Abs(step) >= (last ? FinalSeekStep : MinSeekStep);
        _seekWaiting = worth && !last && now < _nextSeek;
        if (worth && !_seekWaiting)
        {
            double target = Math.Clamp(Estimate(now) + step, 0, Math.Max(0, _media.Duration.TotalSeconds - 1));
            bool ok = await _player.SeekAsync(TimeSpan.FromSeconds(target)).ConfigureAwait(false);
            if (!ok) _scrubProblem ??= $"{_media.App} did not move to the new spot.";
            now = _clock();
            _base = target;
            _baseTime = now;
            _seekedOffset = offset;
            _nextSeek = now + SeekEvery;
        }
        Publish(SliderAxis.Scrub, offset);
    }

    private void Publish(SliderAxis axis, double offset)
    {
        double now = _clock();
        TimeSpan position = TimeSpan.Zero, moved = TimeSpan.Zero;
        if (_media != null)
        {
            double pending = axis == SliderAxis.Scrub && _media.CanSeek ? offset - _seekedOffset : 0;
            double at = Math.Clamp(Estimate(now) + pending, 0, Math.Max(0, _media.Duration.TotalSeconds));
            double untouched = _mediaStart.TotalSeconds + (_media.Playing ? now - _mediaReadAt : 0);
            position = TimeSpan.FromSeconds(at);
            moved = TimeSpan.FromSeconds(at - untouched);
        }
        float? level = _volume == null ? null : _volumeSet ?? _volumeStart;
        _feedback = new SliderFeedback
        {
            Holding = true,
            Axis = _usedAxis,
            VolumeName = _volume?.Name,
            Volume = level is float v ? Math.Clamp(v, 0f, 1f) : null,
            VolumeText = level is float l ? _volume!.Format(l) : null,
            Media = _media,
            Position = position,
            Moved = moved,
            PublishedAt = now,
            Problem = _usedAxis == SliderAxis.Scrub ? _scrubProblem : _usedAxis == SliderAxis.Volume ? _volumeProblem : null,
        };
    }

    private void Finish()
    {
        _open = false;
        var fb = _feedback;
        _feedback = fb with { Holding = false, EndedAt = _clock() };

        if (_usedAxis == SliderAxis.Volume)
        {
            if (_volumeProblem != null) Report?.Invoke(LogKind.Error, _volumeProblem);
            else if (_volume != null && _volumeSet is float set)
                Report?.Invoke(LogKind.Action, $"Hand slider: volume {_volume.Format(_volumeStart)} → {_volume.Format(set)} · {_volume.Name}");
        }
        else if (_usedAxis == SliderAxis.Scrub)
        {
            if (_scrubProblem != null) Report?.Invoke(LogKind.Error, _scrubProblem);
            else if (_media != null)
                Report?.Invoke(LogKind.Action, $"Hand slider: moved {_media.App} from {Time(_mediaStart)} to {Time(TimeSpan.FromSeconds(_base))}");
        }
        (_volume as IDisposable)?.Dispose();
        _volume = null;
    }

    public static string Time(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.Wait(1000); } catch (AggregateException) { }
        (_volume as IDisposable)?.Dispose();
        _stop.Dispose();
    }
}
