using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using RoundSoundMimic.Services;

namespace RoundSoundMimic;

internal enum LyricsAvailability
{
    /// <summary>The lyric request for the current item has not completed yet.</summary>
    Unknown,
    Available,
    Unavailable
}

/// <summary>A parsed lyric sheet: the server's lines plus whether they carry timing.</summary>
public sealed class LyricSet
{
    public LyricSet(List<JellyfinLyricLine> lines, bool isSynced)
    {
        Lines = lines;
        IsSynced = isSynced;
    }

    public IReadOnlyList<JellyfinLyricLine> Lines { get; }

    /// <summary>False for a plain text lyric, where highlighting would be guesswork.</summary>
    public bool IsSynced { get; }
}

/// <summary>
/// Owns lyric fetching, per-item caching, pane open/intent state, and
/// <see cref="Stopwatch"/>-anchored highlight timing between session probes.
/// </summary>
public sealed class LyricsController : ObservableObject
{
    /// <summary>How often the highlighted line is recomputed between session probes.</summary>
    private const int LyricsTickIntervalMs = 120;

    /// <summary>Upper bound on cached lyric sheets before the cache is cleared.</summary>
    private const int LyricsCacheLimit = 48;

    private readonly IJellyfinService _jellyfinService;
    private readonly Action<string, Exception> _logError;
    private readonly Dictionary<string, LyricSet?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private DispatcherTimer? _timer;
    private string _previous = string.Empty;
    private string _current = string.Empty;
    private string _next = string.Empty;
    private LyricSet? _lyrics;
    private string? _itemId;
    private int _generation;
    private bool _intent;
    private LyricsAvailability _availability = LyricsAvailability.Unavailable;
    private string _statusText = string.Empty;
    private int _currentIndex = -1;
    private long _anchorTicks;
    private TimeSpan _anchorAt;

    private bool _hasPlayback;
    private bool _isPaused;
    private long _runTimeTicks;

    public LyricsController(IJellyfinService jellyfinService, Action<string, Exception>? logError = null)
    {
        _jellyfinService = jellyfinService ?? throw new ArgumentNullException(nameof(jellyfinService));
        _logError = logError ?? ((_, _) => { });
    }

    /// <summary>The line before the highlighted one, dimmed above it.</summary>
    public string PreviousLyricText
    {
        get => _previous;
        private set => SetProperty(ref _previous, value);
    }

    /// <summary>The line being sung right now, drawn large.</summary>
    public string CurrentLyricText
    {
        get => _current;
        private set => SetProperty(ref _current, value);
    }

    /// <summary>The line after the highlighted one, dimmed below it.</summary>
    public string NextLyricText
    {
        get => _next;
        private set => SetProperty(ref _next, value);
    }

    /// <summary>True only when the current track actually has lyrics.</summary>
    public bool HasLyrics => _availability == LyricsAvailability.Available;

    /// <summary>
    /// Effective pane visibility: the user wants it AND the track is not known to be
    /// lyric-less. While a lyric fetch is still in flight the availability is Unknown,
    /// which keeps the pane open (and its width stable) instead of collapsing and
    /// re-expanding a moment later.
    /// </summary>
    public bool IsLyricsPaneOpen => _intent && _availability != LyricsAvailability.Unavailable;

    public string LyricsStatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string LyricsMenuText => _availability switch
    {
        LyricsAvailability.Available => _intent ? "Hide Lyrics" : "Show Lyrics",
        LyricsAvailability.Unknown => "Loading Lyrics…",
        _ => "No Lyrics"
    };

    /// <summary>
    /// The menu entry is disabled when there is nothing to show, so the
    /// user is told the truth instead of clicking a dead item.
    /// </summary>
    public bool CanToggleLyrics => _availability != LyricsAvailability.Unavailable;

    public string LyricsTabToolTip => !HasLyrics
        ? "No lyrics for this track"
        : IsLyricsPaneOpen ? "Hide lyrics (L)" : "Show lyrics (L)";

    public void UpdatePlaybackState(bool hasPlayback, bool isPaused, long runTimeTicks)
    {
        var playbackChanged = _hasPlayback != hasPlayback;
        _hasPlayback = hasPlayback;
        _isPaused = isPaused;
        _runTimeTicks = runTimeTicks;

        if (playbackChanged)
        {
            // The lyric timer may have been asked to run before playback was
            // published (a cached sheet is applied while the refresh is still
            // running), so re-evaluate it whenever the idle state flips.
            UpdateTimer();
        }
    }

    /// <summary>
    /// Freezes the lyric clock at its current interpolated position right before
    /// transitioning into a paused state so the highlight does not drift forward.
    /// </summary>
    public long CaptureFreezePositionTicks()
    {
        return GetPositionTicks();
    }

    /// <summary>
    /// Starts tracking lyrics for the item that is now playing. Cached answers are
    /// applied immediately (including a cached "no lyrics"); otherwise the pane
    /// switches to the loading state while the request is in flight.
    /// </summary>
    public void BeginForItem(string? itemId, AppConfig config, long currentPositionTicks)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            Clear();
            return;
        }

        // Same track: already resolved, cached, or a request is still in flight.
        if (string.Equals(_itemId, itemId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _itemId = itemId;
        var generation = ++_generation;
        _lyrics = null;
        _currentIndex = -1;
        SetLines(string.Empty, string.Empty, string.Empty);

        if (_cache.TryGetValue(itemId, out var cached))
        {
            ApplyLyrics(cached, currentPositionTicks);
            return;
        }

        _availability = LyricsAvailability.Unknown;
        LyricsStatusText = "Loading lyrics…";
        PublishState();
        _ = FetchLyricsAsync(config, itemId, generation, currentPositionTicks);
    }

    /// <summary>Called when playback stops or the track cannot be shown.</summary>
    public void Clear()
    {
        _lyrics = null;
        _itemId = null;
        _generation++;
        _currentIndex = -1;
        _availability = LyricsAvailability.Unavailable;
        SetLines(string.Empty, string.Empty, string.Empty);
        LyricsStatusText = string.Empty;
        PublishState();
    }

    /// <summary>Toggles the pane, ignoring the request when the track has no lyrics.</summary>
    public void TogglePane()
    {
        if (_availability == LyricsAvailability.Unavailable)
        {
            return;
        }

        _intent = !_intent;
        PublishState();
        UpdateHighlight(force: true);
    }

    /// <summary>
    /// Records the server-reported position as the new origin for the lyric clock.
    /// Everything between probes is interpolated locally, so the highlight does not
    /// snap forward in one-second steps.
    /// </summary>
    public void AnchorClock(long positionTicks)
    {
        _anchorTicks = Math.Max(0, positionTicks);
        _anchorAt = _clock.Elapsed;
    }

    public void StopTimer()
    {
        _timer?.Stop();
    }

    private async Task FetchLyricsAsync(AppConfig config, string itemId, int generation, long currentPositionTicks)
    {
        JellyfinLyricDto? dto = null;
        try
        {
            dto = await _jellyfinService.GetLyricsAsync(config, itemId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logError("FetchLyricsAsync", ex);
        }

        // Discard a response that belongs to a track the user has already left (or
        // to an older request for the same track): a late lyric sheet must never
        // overwrite the one for the track that is now playing.
        if (generation != _generation ||
            !string.Equals(itemId, _itemId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var set = BuildLyricSet(dto);
        CacheLyrics(itemId, set);
        ApplyLyrics(set, currentPositionTicks);
    }

    public static LyricSet? BuildLyricSet(JellyfinLyricDto? dto)
    {
        var lines = dto?.Lyrics;
        if (lines is null || lines.Count == 0)
        {
            return null;
        }

        // Jellyfin 10.10 leaves Metadata.IsSynced out of the response entirely, so
        // the flag alone would classify every real .lrc as plain text and silently
        // disable highlighting. Timestamps on the lines are the reliable signal;
        // the flag is honoured when a server does send it.
        var isSynced = dto!.Metadata?.IsSynced == true || lines.Any(line => line.Start is not null);
        var ordered = new List<JellyfinLyricLine>(lines);
        if (isSynced)
        {
            // The lookup assumes chronological order; a hand-edited .lrc is not
            // guaranteed to be sorted.
            ordered.Sort((a, b) => (a.Start ?? long.MaxValue).CompareTo(b.Start ?? long.MaxValue));
        }

        return new LyricSet(ordered, isSynced);
    }

    private void ApplyLyrics(LyricSet? set, long currentPositionTicks)
    {
        if (set is null)
        {
            _lyrics = null;
            _availability = LyricsAvailability.Unavailable;
            _currentIndex = -1;
            SetLines(string.Empty, string.Empty, string.Empty);
            LyricsStatusText = "No lyrics for this track";
        }
        else
        {
            _lyrics = set;
            _availability = LyricsAvailability.Available;
            _currentIndex = -1;
            SetLines(string.Empty, string.Empty, string.Empty);
            LyricsStatusText = set.IsSynced ? string.Empty : "Lyrics are not time-synced";
            // Start the clock from the position last reported for this track instead
            // of letting the time since the previous anchor leak into the new sheet.
            AnchorClock(currentPositionTicks);
        }

        PublishState();
        UpdateHighlight(force: true);
    }

    private void CacheLyrics(string itemId, LyricSet? set)
    {
        if (_cache.Count >= LyricsCacheLimit)
        {
            _cache.Clear();
        }

        _cache[itemId] = set;
    }

    private void PublishState()
    {
        OnPropertyChanged(nameof(HasLyrics));
        OnPropertyChanged(nameof(IsLyricsPaneOpen));
        OnPropertyChanged(nameof(LyricsMenuText));
        OnPropertyChanged(nameof(CanToggleLyrics));
        OnPropertyChanged(nameof(LyricsTabToolTip));
        UpdateTimer();
    }

    private long GetPositionTicks()
    {
        if (!_hasPlayback)
        {
            return 0;
        }

        if (_isPaused)
        {
            return _anchorTicks;
        }

        var elapsed = _clock.Elapsed - _anchorAt;
        var ticks = _anchorTicks + (long)(elapsed.TotalSeconds * TimeSpan.TicksPerSecond);
        if (_runTimeTicks > 0)
        {
            ticks = Math.Min(ticks, _runTimeTicks);
        }

        return Math.Max(0, ticks);
    }

    /// <summary>
    /// Recomputes the three displayed lines from the interpolated position. The index
    /// is derived from scratch every time ("last line whose Start is at or before the
    /// position") instead of advancing monotonically, so a backward seek lands on the
    /// right line immediately.
    /// </summary>
    private void UpdateHighlight(bool force = false)
    {
        if (_lyrics is null)
        {
            return;
        }

        var lines = _lyrics.Lines;

        // A plain text lyric has no timing to advance by, so it keeps showing the
        // opening lines while the pane says it is not time-synced.
        if (!_lyrics.IsSynced)
        {
            if (force)
            {
                SetLines(string.Empty, LyricTextAt(lines, 0), LyricTextAt(lines, 1));
            }

            return;
        }

        var position = GetPositionTicks();
        var index = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            // A synced sheet can still contain untimed lines (markers, blank
            // separators). They must not be treated as starting at time zero,
            // otherwise the last such line would win for the whole song.
            if (lines[i].Start is not long start)
            {
                continue;
            }

            if (start > position)
            {
                break;
            }

            index = i;
        }

        if (!force && index == _currentIndex)
        {
            return;
        }

        _currentIndex = index;
        SetLines(
            index > 0 ? LyricTextAt(lines, index - 1) : string.Empty,
            index >= 0 ? LyricTextAt(lines, index) : "♪",
            LyricTextAt(lines, index + 1));
    }

    /// <summary>
    /// An .lrc marks instrumental gaps with an empty line, and those carry a start
    /// time like any other. Rendering them as a note keeps the "something is playing,
    /// nothing is sung" meaning instead of blanking the pane mid-song.
    /// </summary>
    private static string LyricTextAt(IReadOnlyList<JellyfinLyricLine> lines, int index)
    {
        if (index < 0 || index >= lines.Count)
        {
            return string.Empty;
        }

        var text = lines[index].Text;
        return string.IsNullOrWhiteSpace(text) ? "♪" : text.Trim();
    }

    private void SetLines(string previous, string current, string next)
    {
        PreviousLyricText = previous;
        CurrentLyricText = current;
        NextLyricText = next;
    }

    private void UpdateTimer()
    {
        var shouldRun = IsLyricsPaneOpen && _lyrics is { IsSynced: true } && _hasPlayback;
        if (!shouldRun)
        {
            _timer?.Stop();
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(LyricsTickIntervalMs)
            };
            _timer.Tick += (_, _) => UpdateHighlight();
        }

        _timer.Start();
    }
}
