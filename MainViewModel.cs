using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using NAudio.CoreAudioApi;

namespace RoundSoundMimic;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly RoundSoundMimic.Services.IJellyfinService _jellyfinService;
    private readonly RoundSoundMimic.Services.ITrayIconService _trayIconService;
    private string? _lastNotifiedTrackKey;
    // Pending tray balloon. A track change schedules a balloon, but it is only
    // shown once the track has settled for BalloonSettleMs, so rapid Next/Prev
    // clicks collapse into a single notification for the track the user lands on.
    private DispatcherTimer? _balloonTimer;
    private string? _pendingBalloonKey;
    private string _pendingBalloonTitle = string.Empty;
    private string _pendingBalloonArtists = string.Empty;
    private DateTime _lastBalloonShownUtc = DateTime.MinValue;
    private AppConfig _config = new();
    private string? _activeSessionId;
    private long _currentRunTimeTicks;
    private long _currentPositionTicks;
    private bool _isFetching;
    // Set when a manual (button-triggered) fetch arrives while another fetch is
    // already in flight, so the manual refresh is replayed instead of dropped.
    private bool _pendingManualFetch;
    private DateTime _lastPlaybackSeenUtc = DateTime.MinValue;

    // Properties for binding
    private string _titleText = "(no data)";
    private string _artistText = "";
    private string _albumText = "";
    private string _statusText = "Idle";
    private double _progress = 0;
    private ImageSource? _albumArtSource;
    private DoubleCollection? _progressDashArray;
    private string _progressToolTip = "No playback";
    private string _ringBackgroundToolTip = "No playback";
    private bool _isPlayPauseEnabled = true;
    private bool _isPaused = false;
    private bool _hasPlayback = false;
    private string _playCountText = "";
    private string _formatText = "";
    private string _transcodeText = "";
    private string _transcodeToolTip = "";
    private int _volume = 50;
    private int _volumeBeforeMute = 50;
    private bool _isMuted = false;
    private bool _isUpdatingVolume = false;
    private DateTime _lastManualVolumeChangeUtc = DateTime.MinValue;
    private string? _currentItemId;
    private bool _isFavorite = false;
    private double _seekPercent = 0;
    private bool _isUpdatingSeek = false;
    private DateTime _lastManualSeekUtc = DateTime.MinValue;
    private int _seekRequestGeneration = 0;

    // Queue view state. The session only reports item ids, so titles/artists are
    // fetched separately and cached by item id for the lifetime of the process.
    private List<QueueEntry> _queueItems = new();
    private List<JellyfinQueueItem> _sessionQueue = new();
    private readonly Dictionary<string, JellyfinNowPlayingItem> _queueMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _currentPlaylistItemId;
    private string _lastQueueSignature = string.Empty;
    private string _queueStatusText = "Open the queue while a track is playing.";
    private bool _isQueueLoading;

    // Lyrics pane state. The lyric sheet lives next to the audio file on the server
    // (.lrc), so it is fetched per item and cached for the lifetime of the process,
    // including the "no lyrics" answer. Two separate flags decide what is on screen:
    // _lyricsIntent is the user's wish (survives track changes), while
    // _lyricsAvailability is what the current track actually has. The pane is visible
    // only while both agree, so a track without lyrics collapses it and the next
    // track that has them brings it back without another click.
    private readonly Dictionary<string, LyricSet?> _lyricsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Diagnostics.Stopwatch _lyricsClock = System.Diagnostics.Stopwatch.StartNew();
    private DispatcherTimer? _lyricsTimer;
    private string _lyricPrevious = string.Empty;
    private string _lyricCurrent = string.Empty;
    private string _lyricNext = string.Empty;
    private LyricSet? _lyrics;
    private string? _lyricsItemId;
    private int _lyricsGeneration;
    private bool _lyricsIntent;
    private LyricsAvailability _lyricsAvailability = LyricsAvailability.Unavailable;
    private string _lyricsStatusText = string.Empty;
    private int _lyricsCurrentIndex = -1;
    private long _lyricsAnchorTicks;
    private TimeSpan _lyricsAnchorAt;

    /// <summary>How often the highlighted line is recomputed between session probes.</summary>
    private const int LyricsTickIntervalMs = 120;
    /// <summary>Upper bound on cached lyric sheets before the oldest are dropped.</summary>
    private const int LyricsCacheLimit = 48;

    // Timestamp of the session snapshot that produced the current IsPaused value.
    // The newest snapshot wins: a full refresh keeps working (artwork, user data) for
    // a second or more after reading its snapshot, and a probe read in the meantime
    // carries more current information about the play state.
    private DateTime _lastPlayStateReadUtc = DateTime.MinValue;

    // The playback timer drives a 1-second session probe. A LAN Jellyfin server is
    // cheap to query, so position/progress are read directly from it instead of
    // being extrapolated locally. _localRunTimeTicks/_localPositionTicks are kept
    // only to re-seed tracking right after a seek or transport command.
    private DispatcherTimer? _playbackTimer;
    private long _localRunTimeTicks = 0;
    private long _localPositionTicks = 0;

    /// <summary>Debounce window for scrubbing the seek bar before sending a seek request.</summary>
    private const int SeekDebounceMs = 350;

    /// <summary>
    /// Poll cadence used after a transport command while waiting for the target client
    /// to report the change. Only the (cheap) session endpoint is queried, and the
    /// loop exits as soon as the change is visible, so this only costs requests when
    /// the client is slow.
    /// </summary>
    private const int PostCommandRefreshPollMs = 200;
    /// <summary>
    /// Upper bound for the post-command wait before falling back to a full refresh.
    /// A client can take several seconds to report the new track (loading the next
    /// file, buffering), and giving up early handed the job to the 1-second probe,
    /// which made "Next" feel slow by roughly the polling interval.
    /// </summary>
    private const int PostCommandRefreshTimeoutMs = 4000;

    /// <summary>How long a track must stay current before its tray balloon is shown.</summary>
    private const int BalloonSettleMs = 1500;
    /// <summary>Minimum spacing between tray balloons (guards against bursts).</summary>
    private const int BalloonMinIntervalMs = 5000;

    public int Volume
    {
        get => _volume;
        set
        {
            if (SetProperty(ref _volume, value))
            {
                OnPropertyChanged(nameof(VolumeToolTip));
                if (!_isUpdatingVolume)
                {
                    _lastManualVolumeChangeUtc = DateTime.UtcNow;
                    _ = SetVolumeAsync(value, _isMuted);
                }
                if (_isMuted && value > 0)
                {
                    IsMuted = false;
                }
            }
        }
    }

    public string VolumeToolTip => $"Volume: {Volume}%";

    public bool IsMuted
    {
        get => _isMuted;
        set => SetProperty(ref _isMuted, value);
    }

    public ICommand MuteCommand { get; }

    public bool IsFavorite
    {
        get => _isFavorite;
        set => SetProperty(ref _isFavorite, value);
    }

    public ICommand FavoriteCommand { get; }

    /// <summary>
    /// User-accessible seek position as a percentage (0-100).
    /// Dragging the slider updates this property and triggers a seek command;
    /// polling updates it (guarded by _isUpdatingSeek) to reflect server position.
    /// </summary>
    public double SeekPercent
    {
        get => _seekPercent;
        set
        {
            if (SetProperty(ref _seekPercent, value))
            {
                OnPropertyChanged(nameof(SeekToolTip));
                if (!_isUpdatingSeek)
                {
                    _lastManualSeekUtc = DateTime.UtcNow;
                    _ = DebouncedSeekAsync(value);
                }
            }
        }
    }

    public string SeekToolTip
    {
        get
        {
            if (_currentRunTimeTicks <= 0) return "No playback";
            var posTicks = (long)(Math.Clamp(_seekPercent, 0, 100) / 100.0 * _currentRunTimeTicks);
            var pos = TimeSpan.FromTicks(posTicks);
            var total = TimeSpan.FromTicks(_currentRunTimeTicks);
            return $"{FormatTime(pos)} / {FormatTime(total)}";
        }
    }

    public string PlayCountText
    {
        get => _playCountText;
        set => SetProperty(ref _playCountText, value);
    }

    public string FormatText
    {
        get => _formatText;
        set => SetProperty(ref _formatText, value);
    }

    /// <summary>Badge shown when the server transcodes the current track.</summary>
    public string TranscodeText
    {
        get => _transcodeText;
        private set
        {
            if (SetProperty(ref _transcodeText, value))
            {
                OnPropertyChanged(nameof(HasTranscode));
            }
        }
    }

    public bool HasTranscode => !string.IsNullOrEmpty(_transcodeText);

    public string TranscodeToolTip
    {
        get => _transcodeToolTip;
        private set => SetProperty(ref _transcodeToolTip, value);
    }

    public string TitleText
    {
        get => _titleText;
        set => SetProperty(ref _titleText, value);
    }

    public string ArtistText
    {
        get => _artistText;
        set => SetProperty(ref _artistText, value);
    }

    public string AlbumText
    {
        get => _albumText;
        set => SetProperty(ref _albumText, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    /// <summary>True while the queue popup is open; lets probes keep it in sync.</summary>
    public bool IsQueueOpen { get; set; }

    public IReadOnlyList<QueueEntry> QueueItems
    {
        get => _queueItems;
        private set
        {
            _queueItems = value as List<QueueEntry> ?? value.ToList();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasQueueItems));
            OnPropertyChanged(nameof(QueueCountText));
        }
    }

    public bool HasQueueItems => _queueItems.Count > 0;

    public string QueueCountText => _queueItems.Count switch
    {
        0 => string.Empty,
        1 => "1 track",
        _ => $"{_queueItems.Count} tracks"
    };

    public string QueueStatusText
    {
        get => _queueStatusText;
        set => SetProperty(ref _queueStatusText, value);
    }

    /// <summary>The line before the highlighted one, dimmed above it.</summary>
    public string PreviousLyricText
    {
        get => _lyricPrevious;
        private set => SetProperty(ref _lyricPrevious, value);
    }

    /// <summary>The line being sung right now, drawn large.</summary>
    public string CurrentLyricText
    {
        get => _lyricCurrent;
        private set => SetProperty(ref _lyricCurrent, value);
    }

    /// <summary>The line after the highlighted one, dimmed below it.</summary>
    public string NextLyricText
    {
        get => _lyricNext;
        private set => SetProperty(ref _lyricNext, value);
    }

    /// <summary>True only when the current track actually has lyrics.</summary>
    public bool HasLyrics => _lyricsAvailability == LyricsAvailability.Available;

    /// <summary>
    /// Effective pane visibility: the user wants it AND the track is not known to be
    /// lyric-less. While a lyric fetch is still in flight the availability is Unknown,
    /// which keeps the pane open (and its width stable) instead of collapsing and
    /// re-expanding a moment later.
    /// </summary>
    public bool IsLyricsPaneOpen => _lyricsIntent && _lyricsAvailability != LyricsAvailability.Unavailable;

    public string LyricsStatusText
    {
        get => _lyricsStatusText;
        private set => SetProperty(ref _lyricsStatusText, value);
    }

    public string LyricsMenuText => _lyricsAvailability switch
    {
        LyricsAvailability.Available => _lyricsIntent ? "Hide Lyrics" : "Show Lyrics",
        LyricsAvailability.Unknown => "Loading Lyrics…",
        _ => "No Lyrics"
    };

    /// <summary>The menu entry is disabled when there is nothing to show, so the
    /// user is told the truth instead of clicking a dead item.</summary>
    public bool CanToggleLyrics => _lyricsAvailability != LyricsAvailability.Unavailable;

    public string LyricsTabToolTip => !HasLyrics
        ? "No lyrics for this track"
        : IsLyricsPaneOpen ? "Hide lyrics (L)" : "Show lyrics (L)";

    public ICommand ToggleLyricsPaneCommand { get; }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public ImageSource? AlbumArtSource
    {
        get => _albumArtSource;
        set => SetProperty(ref _albumArtSource, value);
    }

    public DoubleCollection? ProgressDashArray
    {
        get => _progressDashArray;
        set => SetProperty(ref _progressDashArray, value);
    }

    public string ProgressToolTip
    {
        get => _progressToolTip;
        set => SetProperty(ref _progressToolTip, value);
    }

    public string RingBackgroundToolTip
    {
        get => _ringBackgroundToolTip;
        set => SetProperty(ref _ringBackgroundToolTip, value);
    }

    public bool IsPlayPauseEnabled
    {
        get => _isPlayPauseEnabled;
        set => SetProperty(ref _isPlayPauseEnabled, value);
    }

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(IsPlaying));
            }
        }
    }

    /// <summary>True while a track is loaded (drives the idle state).</summary>
    public bool HasPlayback
    {
        get => _hasPlayback;
        set
        {
            if (SetProperty(ref _hasPlayback, value))
            {
                OnPropertyChanged(nameof(IsPlaying));
                // The lyric timer may have been asked to run before playback was
                // published (a cached sheet is applied while the refresh is still
                // running), so re-evaluate it whenever the idle state flips.
                UpdateLyricsTimer();
            }
        }
    }

    /// <summary>True while a track is playing (loaded and not paused); drives the vinyl spin.</summary>
    public bool IsPlaying => _hasPlayback && !_isPaused;

    /// <summary>
    /// Applies the paused flag carried by a session snapshot, but only when that
    /// snapshot is newer than the one the current value came from. A full refresh
    /// reads its snapshot and then spends time downloading artwork and user data; a
    /// probe (or a later refresh) that read the session after it is more current, so
    /// letting the older snapshot win would flip the icon back to Play and re-freeze
    /// the vinyl. A snapshot without the flag leaves the value untouched.
    /// </summary>
    private void ApplyPlayState(bool? isPaused, DateTime snapshotUtc)
    {
        if (isPaused is not bool paused || snapshotUtc < _lastPlayStateReadUtc)
        {
            return;
        }

        _lastPlayStateReadUtc = snapshotUtc;

        if (paused && !IsPaused)
        {
            // Freeze the lyric clock at the position it had reached, so a pause does
            // not leave the highlight drifting forward until the next probe.
            var freezeAt = GetLyricsPositionTicks();
            IsPaused = paused;
            AnchorLyricsClock(freezeAt);
            return;
        }

        IsPaused = paused;
    }

    /// <summary>
    /// Publishes the server's transcoding state for the current track. Jellyfin
    /// reports this on the session (TranscodingInfo), and only while a transcode
    /// is actually running, so a null value clears the badge.
    /// </summary>
    private void ApplyTranscoding(JellyfinSession? session)
    {
        var info = session?.TranscodingInfo;
        var reasons = info?.TranscodeReasons;

        // No info, or audio is direct and no reason was reported: nothing to show.
        if (info is null || (info.IsAudioDirect != false && (reasons is null || reasons.Count == 0)))
        {
            TranscodeText = string.Empty;
            TranscodeToolTip = string.Empty;
            return;
        }

        var codec = string.IsNullOrWhiteSpace(info.AudioCodec)
            ? string.Empty
            : $" TO {info.AudioCodec.ToUpperInvariant()}";
        TranscodeText = $"TRANSCODING{codec}";

        TranscodeToolTip = reasons is { Count: > 0 }
            ? "Server-side transcode: " + string.Join(", ", reasons.Select(DescribeTranscodeReason))
            : "The server is converting this track for the player.";
    }

    private static string DescribeTranscodeReason(string reason)
    {
        var chars = new List<char>(reason.Length + 8);
        for (var i = 0; i < reason.Length; i++)
        {
            if (i > 0 && char.IsUpper(reason[i]) && !char.IsUpper(reason[i - 1]))
            {
                chars.Add(' ');
            }

            chars.Add(char.ToLowerInvariant(reason[i]));
        }

        return new string(chars.ToArray());
    }

    // Config properties
    private string _serverUrlText = "";
    private string _apiKeyText = "";
    private string _userIdText = "";

    public string ServerUrlText
    {
        get => _serverUrlText;
        set => SetProperty(ref _serverUrlText, value);
    }

    public string ApiKeyText
    {
        get => _apiKeyText;
        set => SetProperty(ref _apiKeyText, value);
    }

    public string UserIdText
    {
        get => _userIdText;
        set => SetProperty(ref _userIdText, value);
    }

    // Commands
    public ICommand PrevCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand OpenConfigCommand { get; }
    public ICommand MinimizeCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand FetchCommand { get; }
    public ICommand SaveConfigCommand { get; }
    public ICommand CloseConfigCommand { get; }
    public ICommand JumpToQueueItemCommand { get; }

    public MainViewModel(RoundSoundMimic.Services.IJellyfinService jellyfinService, RoundSoundMimic.Services.ITrayIconService trayIconService)
    {
        _jellyfinService = jellyfinService ?? throw new ArgumentNullException(nameof(jellyfinService));
        _trayIconService = trayIconService ?? throw new ArgumentNullException(nameof(trayIconService));

        PrevCommand = new RelayCommand(PrevExecute);
        PlayPauseCommand = new RelayCommand(PlayPauseExecute);
        NextCommand = new RelayCommand(NextExecute);
        OpenConfigCommand = new RelayCommand(OpenConfigExecute);
        MinimizeCommand = new RelayCommand(MinimizeExecute);
        ExitCommand = new RelayCommand(ExitExecute);
        FetchCommand = new RelayCommand(FetchExecute);
        SaveConfigCommand = new RelayCommand(SaveConfigExecute);
        CloseConfigCommand = new RelayCommand(CloseConfigExecute);
        MuteCommand = new RelayCommand(MuteExecute);
        FavoriteCommand = new RelayCommand(ToggleFavoriteExecute);
        JumpToQueueItemCommand = new RelayCommand<QueueEntry>(JumpToQueueItemExecute);
        ToggleLyricsPaneCommand = new RelayCommand(ToggleLyricsPane);
    }



    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    // Command methods
    public async void PrevExecute()
    {
        await SendPlaybackCommandAsync("PreviousTrack");
        await RefreshAfterCommandAsync(expectPlayStateChange: false);
    }

    public async void PlayPauseExecute()
    {
        await SendPlaybackCommandAsync("PlayPause");
        await RefreshAfterCommandAsync(expectPlayStateChange: true);
    }

    public async void NextExecute()
    {
        await SendPlaybackCommandAsync("NextTrack");
        await RefreshAfterCommandAsync(expectPlayStateChange: false);
    }

    /// <summary>
    /// Skips by a signed number of seconds (Left/Right hotkeys).
    /// Applies the jump to the UI immediately and skips the scrub debounce, since a
    /// key press is a discrete command rather than a continuous drag.
    /// </summary>
    public async void SeekRelativeExecute(double seconds)
    {
        if (_currentRunTimeTicks <= 0)
        {
            return;
        }

        var target = _currentPositionTicks + (long)(seconds * TimeSpan.TicksPerSecond);
        var percent = Math.Clamp(target / (double)_currentRunTimeTicks * 100.0, 0, 100);

        _isUpdatingSeek = true;
        SeekPercent = percent;
        _isUpdatingSeek = false;

        await DoSeekAsync(percent);
    }

    /// <summary>
    /// Nudges the local output volume by a signed percentage (Up/Down hotkeys).
    /// Adjusting up while muted unmutes, matching the slider behaviour.
    /// </summary>
    public void AdjustVolumeExecute(int delta)
    {
        if (delta > 0 && _isMuted)
        {
            IsMuted = false;
        }

        Volume = Math.Clamp(Volume + delta, 0, 100);
        StatusText = $"Volume: {Volume}%";
    }

    public void MuteExecute()
    {
        _lastManualVolumeChangeUtc = DateTime.UtcNow;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device != null)
            {
                var volumeControl = device.AudioEndpointVolume;
                volumeControl.Mute = !IsMuted;
                IsMuted = volumeControl.Mute;
                
                // Update volume display if unmuting
                if (!IsMuted)
                {
                    var currentVolume = (int)(volumeControl.MasterVolumeLevelScalar * 100);
                    _isUpdatingVolume = true;
                    Volume = currentVolume;
                    _isUpdatingVolume = false;
                }
                else
                {
                    _volumeBeforeMute = Volume;
                    _isUpdatingVolume = true;
                    Volume = 0;
                    _isUpdatingVolume = false;
                }
                
                OnPropertyChanged(nameof(Volume));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to toggle mute: {ex.Message}");
        }
    }

    public async void ToggleFavoriteExecute()
    {
        if (string.IsNullOrWhiteSpace(_currentItemId))
        {
            StatusText = "No track to favorite";
            return;
        }

        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();

        var newValue = !IsFavorite;
        var ok = await _jellyfinService.SetFavoriteAsync(_config, _currentItemId, newValue);
        if (ok)
        {
            IsFavorite = newValue;
            StatusText = newValue ? "Added to favorites" : "Removed from favorites";
        }
        else
        {
            StatusText = "Favorite update failed";
        }
    }

    public void OpenConfigExecute()
    {
        // This needs to be handled in the View, as it opens a popup
        // For now, we'll assume the View handles it via event
    }

    public void MinimizeExecute()
    {
        var window = System.Windows.Application.Current?.MainWindow;
        if (window is null)
        {
            return;
        }

        window.WindowState = WindowState.Minimized;
        window.Hide();
    }

    public void ExitExecute()
    {
        try
        {
            StartupLogger.Log("MainViewModel.ExitExecute: calling Shutdown");
        }
        catch { }
        System.Windows.Application.Current.Shutdown();
    }

    public async void FetchExecute()
    {
        // Manual refresh from the (debug) fetch button: skip the grace window.
        await FetchNowPlayingAsync(isManualAction: true);
    }

    public async Task SaveConfigAsync()
    {
        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();

        await _config.SaveAsync();
        StatusText = "Config saved";
    }
    
    private async void SaveConfigExecute()
    {
        await SaveConfigAsync();
    }

    public void CloseConfigExecute()
    {
        // This needs to be handled in the View, as it closes a popup
        // For now, we'll just leave this as a placeholder
        // The actual closing of the popup will be handled in the view
    }


    // Config and fetching methods
    public async Task LoadConfigAsync()
    {
        _config = await AppConfig.LoadAsync();
        ServerUrlText = _config.ServerUrl;
        ApiKeyText = _config.ApiKey;
        UserIdText = _config.UserId;
        StatusText = "Config loaded";
        Progress = 0;
    }

    private async Task FetchNowPlayingAsync(bool isManualAction = false)
    {
        if (_isFetching)
        {
            // A fetch is already running. A button-triggered refresh must not be
            // silently dropped (otherwise pressing Next during a revalidation
            // leaves the UI stale until the next periodic check); remember it and
            // replay when the in-flight fetch completes.
            if (isManualAction)
            {
                _pendingManualFetch = true;
            }
            return;
        }

        _isFetching = true;
        IsPlayPauseEnabled = false;
        StatusText = "Fetching...";

        try
        {
            await FetchNowPlayingCoreAsync(isManualAction);
        }
        finally
        {
            _isFetching = false;
            IsPlayPauseEnabled = true;

            // Replay a manual refresh that arrived while this fetch was running
            // (guard against unbounded loops: at most one replay per completion).
            if (_pendingManualFetch && !_isFetching)
            {
                _pendingManualFetch = false;
                _ = FetchNowPlayingAsync(isManualAction: true);
            }
        }
    }

    private async Task FetchNowPlayingCoreAsync(bool isManualAction)
    {
        try
        {
            _config.ServerUrl = ServerUrlText.Trim();
            _config.ApiKey = ApiKeyText.Trim();
            _config.UserId = UserIdText.Trim();

            var session = await FetchActiveSessionAsync(_config);
            var sessionReadUtc = DateTime.UtcNow;
            var nowPlaying = session?.NowPlayingItem;
            // Don't clear _currentItemId here: the grace window below returns early
            // for a "just stopped" session, and the probe needs the old item id to
            // keep detecting playbackEnded until the grace window expires and the
            // UI actually goes idle. Clearing it here froze the last track on screen
            // (cover + spinning vinyl) forever after playback stopped.
            _activeSessionId = session?.Id;
            CaptureQueueSnapshot(session);
            // Only take the play state the server actually reported, and only when
            // this snapshot is the newest one we have seen. During a track-transition
            // gap the session can be missing (the client sent PlaybackStopped but has
            // not reported the next item yet); assuming "playing" there would flash
            // the Pause icon and restart the vinyl spin in the middle of a pause.
            ApplyPlayState(session?.PlayState?.IsPaused, sessionReadUtc);

            if (nowPlaying is null)
            {
                var now = DateTime.UtcNow;
                // If we have seen playback very recently, this may be a brief gap
                // (for example when skipping tracks). Don't clear the UI immediately.
                // A user-initiated refresh (Next/Prev/Play/Pause) skips the grace
                // window so the UI updates to the new state right away.
                if (!isManualAction && now - _lastPlaybackSeenUtc < TimeSpan.FromSeconds(6))
                {
                    StatusText = "Waiting for update...";
                    return;
                }

                TitleText = "(no active playback)";
                HasPlayback = false;
                // Idle is not "paused": clear the flag so the icon does not stay
                // on Play just because the last session happened to be paused.
                IsPaused = false;
                CancelPendingTrayBalloon();
                ArtistText = string.Empty;
                AlbumText = string.Empty;
                AlbumArtSource = null;
                _currentItemId = null;
                ClearLyrics();
                IsFavorite = false;
                _currentRunTimeTicks = 0;
                _currentPositionTicks = 0;
                _localRunTimeTicks = 0;
                _localPositionTicks = 0;
                UpdateSeekFromPosition(0, 0);
                Progress = 0;
                // Clear the ring as well: Progress alone doesn't redraw it, so a
                // stopped session used to leave the last progress arc frozen.
                UpdateProgressRing();
                UpdateTrayNowPlayingText("RoundSound Mimic", string.Empty);
                StatusText = "No active session";
                PlayCountText = "";
                FormatText = "";
                ApplyTranscoding(null);
                _lastPlaybackSeenUtc = DateTime.MinValue;
                ClearQueueState();
                return;
            }

            _currentItemId = nowPlaying.Id;
            BeginLyricsForItem(nowPlaying.Id);
            var title = nowPlaying.Name ?? "(unknown title)";
            var artists = nowPlaying.Artists?.Count > 0
                ? string.Join(", ", nowPlaying.Artists)
                : "(unknown artist)";
            var album = string.IsNullOrWhiteSpace(nowPlaying.Album)
                ? "(unknown album)"
                : nowPlaying.Album;

            TitleText = title.ToUpperInvariant();
            ArtistText = artists.ToUpperInvariant();
            AlbumText = album;
            _lastPlaybackSeenUtc = DateTime.UtcNow;
            HasPlayback = true;
            UpdateTrayNowPlayingText(title, artists);
            _currentRunTimeTicks = nowPlaying.RunTimeTicks ?? 0;
            _currentPositionTicks = session?.PlayState?.PositionTicks ?? 0;
            // Seed the local position used to re-seed tracking after a seek.
            _localRunTimeTicks = _currentRunTimeTicks;
            _localPositionTicks = Math.Min(_currentPositionTicks, Math.Max(0, _currentRunTimeTicks));
            _currentPositionTicks = _localPositionTicks;
            // Anchor the lyric clock to the position this refresh just reported so
            // the highlight is derived from server truth, never from wall time alone.
            AnchorLyricsClock(_currentPositionTicks);
            var artworkKey = BuildArtworkKey(nowPlaying);
            FormatText = nowPlaying.MediaStreams?.FirstOrDefault(s => s.Type == "Audio")?.Codec?.ToUpperInvariant() ?? nowPlaying.Container?.ToUpperInvariant() ?? "";
            ApplyTranscoding(session);

            // Everything the transport UI needs is already in hand, so publish the
            // ring, the seek bar and the play state BEFORE the artwork download and
            // the user-data round trip. Those can take a second or more (server-side
            // cover transcode, remote server) and gating the transport UI on them is
            // what made "Next" feel unresponsive after the track had already switched.
            Progress = GetProgress(session);
            UpdateProgressRing();
            UpdateSeekFromPosition(_currentPositionTicks, _currentRunTimeTicks);

            // The system-volume read goes through NAudio/COM endpoint enumeration and
            // only drives the volume slider, so it is started (never awaited) here,
            // after the track state above.
            UpdateVolumeFromSession(session);

            // Artwork download and user-data (play count / favorite) are independent
            // of each other: run them concurrently instead of serially so the cover
            // and favorite state arrive in one round-trip time, not two.
            var artworkTask = LoadAlbumArtAsync(_config, nowPlaying);
            var userDataTask = string.IsNullOrWhiteSpace(nowPlaying.Id)
                ? Task.CompletedTask
                : _jellyfinService.FetchItemWithUserDataAsync(_config, nowPlaying.Id);
            await Task.WhenAll(artworkTask, userDataTask).ConfigureAwait(true);

            if (userDataTask is Task<JellyfinNowPlayingItem?> completedUserData)
            {
                var itemWithData = await completedUserData.ConfigureAwait(true);
                if (itemWithData?.UserData is JellyfinUserData userData)
                {
                    if (userData.PlayCount is int playCount)
                    {
                        PlayCountText = $"Played {playCount} time{(playCount == 1 ? "" : "s")}";
                    }
                    else
                    {
                        PlayCountText = "";
                    }
                    IsFavorite = userData.IsFavorite ?? false;
                }
            }
            else
            {
                PlayCountText = "";
                IsFavorite = false;
            }
            // Announce the track only once it has settled so a burst of Next/Prev
            // clicks (or session churn after a resume) cannot flood the tray.
            ScheduleTrayBalloon(artworkKey, title, artists);
            StatusText = "Updated";
        }
        catch (Exception ex)
        {
            TitleText = "(error)";
            HasPlayback = false;
            ArtistText = string.Empty;
            AlbumText = string.Empty;
            PlayCountText = "";
            FormatText = "";
            ApplyTranscoding(null);
            AlbumArtSource = null;
            _currentRunTimeTicks = 0;
            _currentPositionTicks = 0;
            Progress = 0;
            UpdateProgressRing();
            UpdateTrayNowPlayingText("RoundSound Mimic", string.Empty);
            StatusText = ex.Message;
            ClearLyrics();
        }
    }

    /// <summary>
    /// Cheap session-metadata check used after transport commands so a changed item
    /// or play state is noticed without the full artwork / user-data pipeline.
    /// Returns the session the server currently reports, or null when nothing plays.
    /// </summary>
    private async Task<JellyfinSession?> PeekSessionSnapshotAsync()
    {
        try
        {
            return await FetchActiveSessionAsync(_config).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            TryLog("PeekSessionSnapshotAsync", ex);
            return null;
        }
    }


    private Task<JellyfinSession?> FetchActiveSessionAsync(AppConfig config)
    {
        return _jellyfinService.FetchActiveSessionAsync(config);
    }

    private async Task LoadAlbumArtAsync(AppConfig config, JellyfinNowPlayingItem item)
    {
        var bytes = await _jellyfinService.GetArtworkBytesAsync(config, item).ConfigureAwait(true);
        if (bytes is null || bytes.Length == 0)
        {
            // Keep the previous cover when the new one can't be fetched. Blanking
            // the art here would leave the widget showing a new title with the
            // previous (or no) cover, which reads as a cover/title mismatch.
            StatusText = "Artwork not available";
            return;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 600;
            image.StreamSource = new System.IO.MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            AlbumArtSource = image;
            UpdateTrayIcon(image);
        }
        catch
        {
            // Same as above: a decode failure shouldn't blank the current cover.
            StatusText = "Artwork load failed";
            return;
        }
    }

    private double GetProgress(JellyfinSession? session)
    {
        var item = session?.NowPlayingItem;
        if (item?.RunTimeTicks is null || item.RunTimeTicks <= 0)
        {
            return 0;
        }

        var position = session?.PlayState?.PositionTicks ?? 0;
        var progress = position / (double)item.RunTimeTicks.Value;
        return Math.Clamp(progress, 0, 1);
    }

    /// <summary>
    /// Reflects the server-side playback position on the seek slider, without
    /// re-triggering a seek. Suppresses updates shortly after a manual seek so the
    /// thumb doesn't fight the user while they are scrubbing.
    /// </summary>
    private void UpdateSeekFromPosition(long positionTicks, long runTimeTicks)
    {
        // Don't overwrite the thumb while the user is actively scrubbing.
        if (DateTime.UtcNow - _lastManualSeekUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        var percent = runTimeTicks > 0 ? Math.Clamp(positionTicks / (double)runTimeTicks * 100.0, 0, 100) : 0.0;
        _isUpdatingSeek = true;
        SeekPercent = percent;
        _isUpdatingSeek = false;
    }

    private void UpdateProgressRing()
    {
        UpdateProgressToolTip();
        var clamped = Math.Clamp(Progress, 0, 1);
        
        // Total length of the ellipse stroke path is 2 * PI * radius
        // For a 600x600 ellipse, the center of the 18-unit stroke is at radius 300
        // Circumference = 2 * PI * 300 = 1884.955
        // StrokeDashArray values are relative to StrokeThickness (18)
        // Full circle in dash units = 1884.955 / 18 = 104.72
        const double totalDashUnits = 104.719755; 
        
        var filledUnits = clamped * totalDashUnits;
        var emptyUnits = totalDashUnits - filledUnits;

        // Update DashArray for the progress ring
        ProgressDashArray = new DoubleCollection { filledUnits, emptyUnits > 0 ? emptyUnits : 0 };
    }

    private void UpdateProgressToolTip()
    {
        if (_currentRunTimeTicks <= 0)
        {
            ProgressToolTip = "No playback";
            RingBackgroundToolTip = "No playback";
            return;
        }

        var total = TimeSpan.FromTicks(_currentRunTimeTicks);
        var position = TimeSpan.FromTicks(Math.Max(0, _currentPositionTicks));
        var remaining = total - position;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        ProgressToolTip = $"Remaining: {FormatTime(remaining)}";
        RingBackgroundToolTip = $"Total: {FormatTime(total)}";
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time.TotalHours >= 1)
        {
            return time.ToString("h\\:mm\\:ss");
        }

        return time.ToString("m\\:ss");
    }

    private static string BuildArtworkKey(JellyfinNowPlayingItem item)
    {
        return string.Join("|", new[]
        {
            item.Id ?? string.Empty,
            item.PrimaryImageTag ?? string.Empty,
            item.AlbumId ?? string.Empty,
            item.AlbumPrimaryImageTag ?? string.Empty
        });
    }

    // Tray icon methods - delegate to service
    /// <summary>
    /// Queues a tray balloon for a newly-seen track. The balloon is only raised
    /// after the track has stayed current for <see cref="BalloonSettleMs"/> ms so a
    /// burst of Next/Prev clicks announces just the track the user settles on.
    /// </summary>
    private void ScheduleTrayBalloon(string artworkKey, string title, string artists)
    {
        if (string.Equals(artworkKey, _lastNotifiedTrackKey, StringComparison.Ordinal))
        {
            // Already announced this track.
            return;
        }

        // A newer track supersedes any pending balloon.
        _pendingBalloonKey = artworkKey;
        _pendingBalloonTitle = title;
        _pendingBalloonArtists = artists;

        if (_balloonTimer is null)
        {
            _balloonTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BalloonSettleMs) };
            _balloonTimer.Tick += (_, _) => FlushTrayBalloon();
        }

        _balloonTimer.Stop();
        _balloonTimer.Start();
    }

    private void CancelPendingTrayBalloon()
    {
        _pendingBalloonKey = null;
        _balloonTimer?.Stop();
    }

    private void FlushTrayBalloon()
    {
        _balloonTimer?.Stop();

        var key = _pendingBalloonKey;
        if (key is null)
        {
            return;
        }

        var title = _pendingBalloonTitle;
        var artists = _pendingBalloonArtists;
        _pendingBalloonKey = null;

        if (string.Equals(key, _lastNotifiedTrackKey, StringComparison.Ordinal))
        {
            return;
        }

        // Mark it seen either way so it is never announced later; only raise the
        // balloon if enough time has passed since the previous one (this is what
        // stops a post-sleep burst of track changes from stacking up toasts).
        _lastNotifiedTrackKey = key;
        if (DateTime.UtcNow - _lastBalloonShownUtc < TimeSpan.FromMilliseconds(BalloonMinIntervalMs))
        {
            return;
        }

        _lastBalloonShownUtc = DateTime.UtcNow;
        ShowTrayBalloon(title, artists);
    }

    private void UpdateTrayIcon(ImageSource source)
    {
        _trayIconService.UpdateTrayIcon(source);
    }

    private void ShowTrayBalloon(string title, string artists)
    {
        _trayIconService.ShowTrayBalloon(title, artists);
    }

    private void UpdateTrayNowPlayingText(string title, string artists)
    {
        _trayIconService.UpdateTrayNowPlayingText(title, artists);
    }

    private async Task SendPlaybackCommandAsync(string command)
    {
        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();
        var sessionId = await EnsureActiveSessionIdAsync();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            StatusText = "No active session";
            return;
        }
        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();

        var ok = await _jellyfinService.SendPlaybackCommandAsync(_config, command, sessionId);
        StatusText = ok ? $"Command sent: {command}" : $"Command failed";
    }

    private async Task DebouncedSeekAsync(double percent)
    {
        // Debounce: while the user is scrubbing, later drag values supersede earlier
        // ones. Only the most recent value that has "settled" for the debounce window
        // actually triggers a seek request, avoiding a flood of server calls.
        var generation = ++_seekRequestGeneration;
        await Task.Delay(SeekDebounceMs);
        if (generation != _seekRequestGeneration)
        {
            // A newer scrub value arrived; drop this stale request.
            return;
        }

        await DoSeekAsync(percent);
    }

    private async Task DoSeekAsync(double percent)
    {
        if (_currentRunTimeTicks <= 0)
        {
            return;
        }

        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();
        var sessionId = await EnsureActiveSessionIdAsync();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            StatusText = "No active session";
            return;
        }

        var ticks = (long)(Math.Clamp(percent, 0, 100) / 100.0 * _currentRunTimeTicks);
        var ok = await _jellyfinService.SeekAsync(_config, sessionId, ticks);
        if (ok)
        {
            StatusText = "Seeked";

            // Re-seed local position tracking from the seek target so the ring,
            // slider and extrapolated position reflect the new spot immediately
            // instead of continuing from the stale pre-seek position.
            _localPositionTicks = ticks;
            _localRunTimeTicks = _currentRunTimeTicks;
            _currentPositionTicks = _localPositionTicks;
            SyncUiFromLocalPosition();
        }
        else
        {
            StatusText = "Seek failed";
        }
    }

    private async Task SetVolumeAsync(int volume, bool isMuted)
    {
        await Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (device != null)
                {
                    var volumeControl = device.AudioEndpointVolume;
                    volumeControl.MasterVolumeLevelScalar = volume / 100.0f;
                    volumeControl.Mute = isMuted;
                }
            }
            catch (Exception ex)
            {
                // Log error but don't show to user since this is background operation
                System.Diagnostics.Debug.WriteLine($"Failed to set system volume: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Starts a refresh of the volume slider from the system volume. The read goes
    /// through NAudio/COM endpoint enumeration, which can stall for hundreds of
    /// milliseconds (and seconds on machines with a Bluetooth or disconnected
    /// endpoint), so it runs on a worker thread and applies its result on the UI
    /// thread. It never blocks the track/play-state pipeline.
    /// </summary>
    internal void UpdateVolumeFromSession(JellyfinSession? session)
    {
        _ = RefreshSystemVolumeAsync();
    }

    private async Task RefreshSystemVolumeAsync()
    {
        try
        {
            var (currentVolume, currentMuted) = await Task.Run(() =>
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var volumeControl = device.AudioEndpointVolume;
                return ((int)(volumeControl.MasterVolumeLevelScalar * 100), volumeControl.Mute);
            }).ConfigureAwait(true);

            if (DateTime.UtcNow - _lastManualVolumeChangeUtc > TimeSpan.FromSeconds(2))
            {
                _isUpdatingVolume = true;
                Volume = currentVolume;
                _isUpdatingVolume = false;
                IsMuted = currentMuted;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to get system volume: {ex.Message}");
        }
    }

    /// <summary>
    /// Reloads the queue popup. The session snapshot supplies the queue order and
    /// the current entry; the bulk item lookup supplies titles/artists for entries
    /// that are not cached yet.
    /// </summary>
    public async Task RefreshQueueAsync()
    {
        if (_isQueueLoading)
        {
            return;
        }

        _isQueueLoading = true;
        QueueStatusText = "Loading queue...";

        try
        {
            _config.ServerUrl = ServerUrlText.Trim();
            _config.ApiKey = ApiKeyText.Trim();
            _config.UserId = UserIdText.Trim();

            var session = await FetchActiveSessionAsync(_config).ConfigureAwait(true);
            if (session is null || session.NowPlayingItem is null)
            {
                QueueItems = new List<QueueEntry>();
                QueueStatusText = "Nothing is playing.";
                return;
            }

            _activeSessionId = session.Id;
            CaptureQueueSnapshot(session);

            if (_sessionQueue.Count == 0)
            {
                QueueItems = new List<QueueEntry>();
                QueueStatusText = "This player does not report its queue.";
                return;
            }

            var ids = _sessionQueue
                .Select(q => q.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var missing = ids.Where(id => !_queueMetadataCache.ContainsKey(id)).ToList();

            if (missing.Count > 0)
            {
                var fetched = await _jellyfinService.FetchItemsAsync(_config, missing).ConfigureAwait(true);
                foreach (var item in fetched)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id))
                    {
                        _queueMetadataCache[item.Id] = item;
                    }
                }
            }

            RebuildQueueItems();
            QueueStatusText = _queueItems.Count == 0 ? "The queue is empty." : string.Empty;
        }
        catch (Exception ex)
        {
            TryLog("RefreshQueueAsync", ex);
            QueueStatusText = "Could not load the queue.";
        }
        finally
        {
            _isQueueLoading = false;
        }
    }

    private async void JumpToQueueItemExecute(QueueEntry entry)
    {
        if (entry is null || _sessionQueue.Count == 0)
        {
            return;
        }

        // Jellyfin only reports ids in the session queue. Re-send the whole queue
        // with PlayNow and the target index; this is how its own clients jump
        // within a remote session's queue.
        var ids = new List<string>(_sessionQueue.Count);
        foreach (var queued in _sessionQueue)
        {
            if (string.IsNullOrWhiteSpace(queued.Id))
            {
                QueueStatusText = "The queue contains an invalid item.";
                return;
            }

            ids.Add(queued.Id);
        }

        var index = -1;
        if (!string.IsNullOrWhiteSpace(entry.PlaylistItemId))
        {
            index = _sessionQueue.FindIndex(q =>
                string.Equals(q.PlaylistItemId, entry.PlaylistItemId, StringComparison.OrdinalIgnoreCase));
        }
        if (index < 0 && !string.IsNullOrWhiteSpace(entry.Id))
        {
            index = _sessionQueue.FindIndex(q =>
                string.Equals(q.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
        }
        if (index < 0 || index >= ids.Count)
        {
            QueueStatusText = "That track is no longer in the queue.";
            return;
        }

        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();

        var sessionId = await EnsureActiveSessionIdAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            QueueStatusText = "No active session to control.";
            return;
        }

        QueueStatusText = $"Jumping to {entry.Title}...";
        var sent = await _jellyfinService.PlayQueueItemAsync(_config, sessionId, ids, index).ConfigureAwait(true);
        if (!sent)
        {
            QueueStatusText = "Could not jump to that track.";
            return;
        }

        await RefreshAfterCommandAsync(expectPlayStateChange: false).ConfigureAwait(true);
        await RefreshQueueAsync().ConfigureAwait(true);
    }

    /// <summary>Stores the queue portion of a session snapshot without touching the UI.</summary>
    private void CaptureQueueSnapshot(JellyfinSession? session)
    {
        if (session is null)
        {
            return;
        }

        if (session.NowPlayingQueue is { } rootQueue)
        {
            _sessionQueue = rootQueue;
        }
        else if (session.PlayState?.NowPlayingQueue is { } playStateQueue)
        {
            _sessionQueue = playStateQueue;
        }

        _currentPlaylistItemId = session.PlaylistItemId ?? session.PlayState?.PlaylistItemId;

        // While the popup is open, keep the current-track highlight in sync with the
        // probe. Titles are already cached after the first load, so this is free.
        if (IsQueueOpen && BuildQueueSignature() != _lastQueueSignature)
        {
            RebuildQueueItems();
            if (_sessionQueue.Any(q =>
                    !string.IsNullOrWhiteSpace(q.Id) && !_queueMetadataCache.ContainsKey(q.Id)))
            {
                _ = RefreshQueueAsync();
            }
        }
    }

    private void ClearQueueState()
    {
        _sessionQueue = new List<JellyfinQueueItem>();
        _currentPlaylistItemId = null;
        _lastQueueSignature = string.Empty;
        QueueItems = new List<QueueEntry>();
        if (!_isQueueLoading)
        {
            QueueStatusText = "Nothing is playing.";
        }
    }

    private void RebuildQueueItems()
    {
        var entries = new List<QueueEntry>(_sessionQueue.Count);
        for (var i = 0; i < _sessionQueue.Count; i++)
        {
            var queued = _sessionQueue[i];
            if (string.IsNullOrWhiteSpace(queued.Id))
            {
                continue;
            }

            _queueMetadataCache.TryGetValue(queued.Id, out var metadata);
            var subtitle = metadata?.Artists?.Count > 0
                ? string.Join(", ", metadata.Artists)
                : metadata?.Album ?? string.Empty;
            var isCurrent = !string.IsNullOrWhiteSpace(_currentPlaylistItemId)
                ? string.Equals(queued.PlaylistItemId, _currentPlaylistItemId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(queued.Id, _currentItemId, StringComparison.OrdinalIgnoreCase);

            entries.Add(new QueueEntry
            {
                Id = queued.Id,
                PlaylistItemId = queued.PlaylistItemId,
                Title = metadata?.Name ?? "Loading...",
                Subtitle = subtitle,
                IsCurrent = isCurrent
            });
        }

        _lastQueueSignature = BuildQueueSignature();
        QueueItems = entries;
    }

    private string BuildQueueSignature()
    {
        var parts = new List<string>(_sessionQueue.Count + 2)
        {
            _currentItemId ?? string.Empty,
            _currentPlaylistItemId ?? string.Empty
        };
        foreach (var queued in _sessionQueue)
        {
            parts.Add($"{queued.Id}|{queued.PlaylistItemId}");
        }
        return string.Join(";", parts);
    }

    private async Task<string?> EnsureActiveSessionIdAsync()
    {
        if (!string.IsNullOrWhiteSpace(_activeSessionId))
        {
            return _activeSessionId;
        }

        try
        {
            var session = await FetchActiveSessionAsync(_config);
            _activeSessionId = session?.Id;
            CaptureQueueSnapshot(session);
            ApplyPlayState(session?.PlayState?.IsPaused, DateTime.UtcNow);
            return _activeSessionId;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Refreshes the UI after a transport command (Next/Prev/PlayPause). The previous
    /// fixed 300 ms sleep raced the target client: if the client hadn't advanced yet,
    /// the fetch returned the OLD track and the cover/title stayed stale until the
    /// next periodic revalidation. Instead, poll the cheap session endpoint until the
    /// server actually reflects the command — bounded by PostCommandRefreshTimeoutMs —
    /// and only then do the full refresh. The first peek is immediate, so a client that
    /// reports quickly is not delayed by a poll interval.
    /// </summary>
    /// <param name="expectPlayStateChange">
    /// True for PlayPause, where a flipped paused flag is the evidence that the command
    /// landed. For Next/Prev a flipped flag is not evidence: clients briefly report the
    /// outgoing item as paused while they load the next file, and treating that as
    /// "done" refreshed the OLD track and left the widget on it until the next probe.
    /// </param>
    private async Task RefreshAfterCommandAsync(bool expectPlayStateChange)
    {
        var previousItemId = _currentItemId;
        var previousIsPaused = IsPaused;
        var previousPositionTicks = _localPositionTicks;
        var commandSentUtc = DateTime.UtcNow;
        var deadline = commandSentUtc + TimeSpan.FromMilliseconds(PostCommandRefreshTimeoutMs);
        var detectedUtc = DateTime.MinValue;

        while (true)
        {
            var session = await PeekSessionSnapshotAsync().ConfigureAwait(true);
            var serverItemId = session?.NowPlayingItem?.Id;
            var serverIsPaused = session?.PlayState?.IsPaused;
            var serverPositionTicks = session?.PlayState?.PositionTicks;

            var itemChanged = !string.IsNullOrWhiteSpace(serverItemId) &&
                              !string.Equals(serverItemId, previousItemId, StringComparison.OrdinalIgnoreCase);
            var playStateFlipped = serverIsPaused.HasValue && serverIsPaused.Value != previousIsPaused;
            // Prev on many Jellyfin clients restarts the current song instead of
            // going to the previous item; that shows up as position rewinding,
            // not as a new item. A >2 s backwards jump means "it happened".
            var positionRewound = serverPositionTicks.HasValue && previousPositionTicks > 0 &&
                                  serverPositionTicks.Value < previousPositionTicks - TimeSpan.FromSeconds(2).Ticks;

            // Session gone (playback stopped), the target client switched songs, the
            // play state flipped (PlayPause only), or the position jumped back -> the
            // command took effect, so do the full refresh.
            if (session is null ||
                serverIsPaused is null ||
                itemChanged ||
                positionRewound ||
                (expectPlayStateChange && playStateFlipped))
            {
                detectedUtc = DateTime.UtcNow;
                break;
            }

            if (DateTime.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(PostCommandRefreshPollMs).ConfigureAwait(true);
        }

        await FetchNowPlayingAsync(isManualAction: true);

        // One line per transport command: it separates "the client/server had not
        // moved yet" from "we were slow", which is otherwise invisible in a bug report.
        var detected = detectedUtc == DateTime.MinValue
            ? "not seen (timeout)"
            : $"{(detectedUtc - commandSentUtc).TotalMilliseconds:0} ms";
        StartupLogger.Log(
            $"Transport refresh: change detected after {detected}, UI refreshed after {(DateTime.UtcNow - commandSentUtc).TotalMilliseconds:0} ms " +
            $"(item {previousItemId ?? "-"} -> {_currentItemId ?? "-"}, paused {previousIsPaused} -> {IsPaused})");
    }

    // Methods to call from View
    public void OnLoaded()
    {
        StartupLogger.Log("MainViewModel.OnLoaded: start");
        StartPlaybackTimer();
        StartupLogger.Log("MainViewModel.OnLoaded: complete");
    }

    public void OnClosed()
    {
        StopPlaybackTimer();
        _balloonTimer?.Stop();
        _lyricsTimer?.Stop();
    }

    private void StartPlaybackTimer()
    {
        if (_playbackTimer is not null)
        {
            return;
        }

        _playbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _playbackTimer.Tick += OnPlaybackTimerTick;
        _playbackTimer.Start();
    }

    private void StopPlaybackTimer()
    {
        _playbackTimer?.Stop();
        _playbackTimer = null;
    }

    /// <summary>
    /// Simple 1-second probe. Every tick we ask the server for the active session.
    /// When the now-playing item changes (a song ended and the next one began, or
    /// playback started/stopped) we run a full refresh so the cover, title, artist
    /// and album update immediately. When the item is unchanged we keep the play
    /// state, the progress ring and the seek bar in sync from the server-reported
    /// position. The cheap part of the probe deliberately runs even while a full
    /// refresh is in flight: that refresh can spend a second or more downloading
    /// artwork, and the icon / vinyl spin / ring must not sit on stale values for
    /// that whole time.
    /// </summary>
    private async void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        await ProbeNowPlayingAsync();
    }

    private async Task ProbeNowPlayingAsync()
    {
        try
        {
            _config.ServerUrl = ServerUrlText.Trim();
            _config.ApiKey = ApiKeyText.Trim();
            _config.UserId = UserIdText.Trim();

            var session = await FetchActiveSessionAsync(_config).ConfigureAwait(true);
            var sessionReadUtc = DateTime.UtcNow;
            var nowPlaying = session?.NowPlayingItem;
            var serverItemId = nowPlaying?.Id;
            CaptureQueueSnapshot(session);

            var itemChanged = !string.Equals(serverItemId, _currentItemId, StringComparison.OrdinalIgnoreCase);
            var playbackStarted = nowPlaying is not null && _currentItemId is null;
            var playbackEnded = nowPlaying is null && _currentItemId is not null;

            // Full refresh when the track changed or playback started/stopped. This
            // is what keeps the cover/title/artist in sync when a song finishes and
            // the next one begins. A refresh already in flight is left to finish (it
            // covers the same change); starting a second one would only add load.
            if ((itemChanged || playbackStarted || playbackEnded) && !_isFetching)
            {
                await FetchNowPlayingAsync();
                return;
            }

            if (nowPlaying is not null)
            {
                // The play state belongs to the session, not to one track, so it is
                // applied even while a refresh for a new item is still downloading.
                // Without this the icon and the vinyl spin could sit on a transient
                // "paused" for the whole artwork download. The newest snapshot wins
                // (see ApplyPlayState).
                ApplyPlayState(session?.PlayState?.IsPaused, sessionReadUtc);
                ApplyTranscoding(session);

                // Position/seek are only synced for the track the UI is already
                // showing; otherwise the ring would jump to the new track before its
                // cover and title arrive.
                if (!itemChanged && DateTime.UtcNow - _lastManualSeekUtc >= TimeSpan.FromSeconds(2))
                {
                    _currentRunTimeTicks = nowPlaying.RunTimeTicks ?? _currentRunTimeTicks;
                    _currentPositionTicks = session?.PlayState?.PositionTicks ?? 0;
                    AnchorLyricsClock(_currentPositionTicks);
                    Progress = GetProgress(session);
                    UpdateProgressRing();
                    UpdateSeekFromPosition(_currentPositionTicks, _currentRunTimeTicks);
                }
            }
        }
        catch (Exception ex)
        {
            TryLog("ProbeNowPlayingAsync", ex);
        }
    }

    // ---- Lyrics -----------------------------------------------------------------

    /// <summary>
    /// Starts tracking lyrics for the item that is now playing. Cached answers are
    /// applied immediately (including a cached "no lyrics"); otherwise the pane
    /// switches to the loading state while the request is in flight.
    /// </summary>
    private void BeginLyricsForItem(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            ClearLyrics();
            return;
        }

        // Same track: already resolved, cached, or a request is still in flight.
        if (string.Equals(_lyricsItemId, itemId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lyricsItemId = itemId;
        var generation = ++_lyricsGeneration;
        _lyrics = null;
        _lyricsCurrentIndex = -1;
        SetLyricLines(string.Empty, string.Empty, string.Empty);

        if (_lyricsCache.TryGetValue(itemId, out var cached))
        {
            ApplyLyrics(cached);
            return;
        }

        _lyricsAvailability = LyricsAvailability.Unknown;
        LyricsStatusText = "Loading lyrics…";
        PublishLyricsState();
        _ = FetchLyricsAsync(itemId, generation);
    }

    private async Task FetchLyricsAsync(string itemId, int generation)
    {
        JellyfinLyricDto? dto = null;
        try
        {
            dto = await _jellyfinService.GetLyricsAsync(_config, itemId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            TryLog("FetchLyricsAsync", ex);
        }

        // Discard a response that belongs to a track the user has already left (or
        // to an older request for the same track): a late lyric sheet must never
        // overwrite the one for the track that is now playing.
        if (generation != _lyricsGeneration ||
            !string.Equals(itemId, _currentItemId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var set = BuildLyricSet(dto);
        CacheLyrics(itemId, set);
        ApplyLyrics(set);
    }

    private static LyricSet? BuildLyricSet(JellyfinLyricDto? dto)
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

    private void ApplyLyrics(LyricSet? set)
    {
        if (set is null)
        {
            _lyrics = null;
            _lyricsAvailability = LyricsAvailability.Unavailable;
            _lyricsCurrentIndex = -1;
            SetLyricLines(string.Empty, string.Empty, string.Empty);
            LyricsStatusText = "No lyrics for this track";
        }
        else
        {
            _lyrics = set;
            _lyricsAvailability = LyricsAvailability.Available;
            _lyricsCurrentIndex = -1;
            SetLyricLines(string.Empty, string.Empty, string.Empty);
            LyricsStatusText = set.IsSynced ? string.Empty : "Lyrics are not time-synced";
            // Start the clock from the position last reported for this track instead
            // of letting the time since the previous anchor leak into the new sheet.
            AnchorLyricsClock(_currentPositionTicks);
        }

        PublishLyricsState();
        UpdateLyricsHighlight(force: true);
    }

    /// <summary>Called when playback stops or the track cannot be shown.</summary>
    private void ClearLyrics()
    {
        _lyrics = null;
        _lyricsItemId = null;
        _lyricsGeneration++;
        _lyricsCurrentIndex = -1;
        _lyricsAvailability = LyricsAvailability.Unavailable;
        SetLyricLines(string.Empty, string.Empty, string.Empty);
        LyricsStatusText = string.Empty;
        PublishLyricsState();
    }

    private void CacheLyrics(string itemId, LyricSet? set)
    {
        if (_lyricsCache.Count >= LyricsCacheLimit)
        {
            _lyricsCache.Clear();
        }

        _lyricsCache[itemId] = set;
    }

    /// <summary>Toggles the pane, ignoring the request when the track has no lyrics.</summary>
    public void ToggleLyricsPane()
    {
        if (_lyricsAvailability == LyricsAvailability.Unavailable)
        {
            return;
        }

        _lyricsIntent = !_lyricsIntent;
        PublishLyricsState();
        UpdateLyricsHighlight(force: true);
    }

    private void PublishLyricsState()
    {
        OnPropertyChanged(nameof(HasLyrics));
        OnPropertyChanged(nameof(IsLyricsPaneOpen));
        OnPropertyChanged(nameof(LyricsMenuText));
        OnPropertyChanged(nameof(CanToggleLyrics));
        OnPropertyChanged(nameof(LyricsTabToolTip));
        UpdateLyricsTimer();
    }

    /// <summary>
    /// Records the server-reported position as the new origin for the lyric clock.
    /// Everything between probes is interpolated locally, so the highlight does not
    /// snap forward in one-second steps. Every assignment of _currentPositionTicks
    /// from server truth must call this.
    /// </summary>
    private void AnchorLyricsClock(long positionTicks)
    {
        _lyricsAnchorTicks = Math.Max(0, positionTicks);
        _lyricsAnchorAt = _lyricsClock.Elapsed;
    }

    private long GetLyricsPositionTicks()
    {
        if (!HasPlayback)
        {
            return 0;
        }

        if (IsPaused)
        {
            return _lyricsAnchorTicks;
        }

        var elapsed = _lyricsClock.Elapsed - _lyricsAnchorAt;
        var ticks = _lyricsAnchorTicks + (long)(elapsed.TotalSeconds * TimeSpan.TicksPerSecond);
        if (_currentRunTimeTicks > 0)
        {
            ticks = Math.Min(ticks, _currentRunTimeTicks);
        }

        return Math.Max(0, ticks);
    }

    /// <summary>
    /// Recomputes the three displayed lines from the interpolated position. The index
    /// is derived from scratch every time ("last line whose Start is at or before the
    /// position") instead of advancing monotonically, so a backward seek lands on the
    /// right line immediately.
    /// </summary>
    private void UpdateLyricsHighlight(bool force = false)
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
                SetLyricLines(string.Empty, LyricTextAt(lines, 0), LyricTextAt(lines, 1));
            }

            return;
        }

        var position = GetLyricsPositionTicks();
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

        if (!force && index == _lyricsCurrentIndex)
        {
            return;
        }

        _lyricsCurrentIndex = index;
        SetLyricLines(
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

    private void SetLyricLines(string previous, string current, string next)
    {
        PreviousLyricText = previous;
        CurrentLyricText = current;
        NextLyricText = next;
    }

    private void UpdateLyricsTimer()
    {
        var shouldRun = IsLyricsPaneOpen && _lyrics is { IsSynced: true } && HasPlayback;
        if (!shouldRun)
        {
            _lyricsTimer?.Stop();
            return;
        }

        if (_lyricsTimer is null)
        {
            _lyricsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(LyricsTickIntervalMs)
            };
            _lyricsTimer.Tick += (_, _) => UpdateLyricsHighlight();
        }

        _lyricsTimer.Start();
    }

    private void SyncUiFromLocalPosition()
    {
        _currentPositionTicks = _localPositionTicks;
        AnchorLyricsClock(_currentPositionTicks);
        Progress = _localRunTimeTicks > 0 ? Math.Clamp(_localPositionTicks / (double)_localRunTimeTicks, 0, 1) : 0;
        UpdateProgressRing();
        UpdateSeekFromPosition(_localPositionTicks, _localRunTimeTicks);
    }

    private static void TryLog(string tag, Exception ex)
    {
        StartupLogger.Log($"{tag}: {ex}");
    }


}

public class RelayCommand<T> : ICommand
    where T : class
{
    private readonly Action<T> _execute;
    private readonly Func<T, bool>? _canExecute;

    public RelayCommand(Action<T> execute, Func<T, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter)
        => parameter is T value && (_canExecute?.Invoke(value) ?? true);

    public void Execute(object? parameter)
    {
        if (parameter is T value)
        {
            _execute(value);
        }
    }
}

public sealed class QueueEntry
{
    public string? Id { get; init; }
    public string? PlaylistItemId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }
}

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

public class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();
}