using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RoundSoundMimic.Services;

namespace RoundSoundMimic;

public class MainViewModel : ObservableObject
{
    private readonly IJellyfinService _jellyfinService;
    private readonly ITrayIconService _trayIconService;
    private readonly ISystemVolumeService _volumeService;
    private readonly LyricsController _lyrics;
    private readonly QueueController _queue;
    private readonly TrayBalloonScheduler _trayBalloons;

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
    private bool _isMuted = false;
    private bool _isUpdatingVolume = false;
    private DateTime _lastManualVolumeChangeUtc = DateTime.MinValue;
    private string? _currentItemId;
    private bool _isFavorite = false;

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

    // Config properties
    private string _serverUrlText = "";
    private string _apiKeyText = "";
    private string _userIdText = "";

    public MainViewModel(
        IJellyfinService jellyfinService,
        ITrayIconService trayIconService,
        ISystemVolumeService? volumeService = null)
    {
        _jellyfinService = jellyfinService ?? throw new ArgumentNullException(nameof(jellyfinService));
        _trayIconService = trayIconService ?? throw new ArgumentNullException(nameof(trayIconService));
        _volumeService = volumeService ?? new SystemVolumeService();

        _lyrics = new LyricsController(_jellyfinService, TryLog);
        _lyrics.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);

        _queue = new QueueController(_jellyfinService, TryLog);
        _queue.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);

        _trayBalloons = new TrayBalloonScheduler(_trayIconService);

        PrevCommand = new RelayCommand(PrevExecute);
        PlayPauseCommand = new RelayCommand(PlayPauseExecute);
        NextCommand = new RelayCommand(NextExecute);
        MinimizeCommand = new RelayCommand(MinimizeExecute);
        ExitCommand = new RelayCommand(ExitExecute);
        FetchCommand = new RelayCommand(FetchExecute);
        SaveConfigCommand = new RelayCommand(SaveConfigExecute);
        MuteCommand = new RelayCommand(MuteExecute);
        FavoriteCommand = new RelayCommand(ToggleFavoriteExecute);
        JumpToQueueItemCommand = new RelayCommand<QueueEntry>(JumpToQueueItemExecute);
        ToggleLyricsPaneCommand = new RelayCommand(ToggleLyricsPane);
    }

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
                    _ = _volumeService.SetVolumeAsync(value, _isMuted);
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

    public bool IsFavorite
    {
        get => _isFavorite;
        set => SetProperty(ref _isFavorite, value);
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
                SyncLyricsPlaybackState();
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
                SyncLyricsPlaybackState();
                OnPropertyChanged(nameof(IsPlaying));
            }
        }
    }

    /// <summary>True while a track is playing (loaded and not paused); drives the vinyl spin.</summary>
    public bool IsPlaying => _hasPlayback && !_isPaused;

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

    // Queue pass-through properties (delegated to QueueController)
    public bool IsQueueOpen
    {
        get => _queue.IsQueueOpen;
        set => _queue.IsQueueOpen = value;
    }

    public IReadOnlyList<QueueEntry> QueueItems => _queue.QueueItems;
    public bool HasQueueItems => _queue.HasQueueItems;
    public string QueueCountText => _queue.QueueCountText;
    public string QueueStatusText
    {
        get => _queue.QueueStatusText;
        set => _queue.QueueStatusText = value;
    }

    // Lyrics pass-through properties (delegated to LyricsController)
    public string PreviousLyricText => _lyrics.PreviousLyricText;
    public string CurrentLyricText => _lyrics.CurrentLyricText;
    public string NextLyricText => _lyrics.NextLyricText;
    public bool HasLyrics => _lyrics.HasLyrics;
    public bool IsLyricsPaneOpen => _lyrics.IsLyricsPaneOpen;
    public string LyricsStatusText => _lyrics.LyricsStatusText;
    public string LyricsMenuText => _lyrics.LyricsMenuText;
    public bool CanToggleLyrics => _lyrics.CanToggleLyrics;
    public string LyricsTabToolTip => _lyrics.LyricsTabToolTip;

    // Commands
    public ICommand PrevCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand MinimizeCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand FetchCommand { get; }
    public ICommand SaveConfigCommand { get; }
    public ICommand MuteCommand { get; }
    public ICommand FavoriteCommand { get; }
    public ICommand JumpToQueueItemCommand { get; }
    public ICommand ToggleLyricsPaneCommand { get; }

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
    /// Applies the jump to the UI immediately and skips any scrub debounce.
    /// </summary>
    public async void SeekRelativeExecute(double seconds)
    {
        if (_currentRunTimeTicks <= 0)
        {
            return;
        }

        var target = _currentPositionTicks + (long)(seconds * TimeSpan.TicksPerSecond);
        var percent = Math.Clamp(target / (double)_currentRunTimeTicks * 100.0, 0, 100);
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
        var result = _volumeService.ToggleMute();
        if (result is not var (volume, isMuted))
        {
            return;
        }

        IsMuted = isMuted;
        _isUpdatingVolume = true;
        Volume = volume;
        _isUpdatingVolume = false;
        OnPropertyChanged(nameof(Volume));
    }

    public async void ToggleFavoriteExecute()
    {
        if (string.IsNullOrWhiteSpace(_currentItemId))
        {
            StatusText = "No track to favorite";
            return;
        }

        var config = SyncConfigFromInputs();
        var newValue = !IsFavorite;
        var ok = await _jellyfinService.SetFavoriteAsync(config, _currentItemId, newValue);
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

    public void MinimizeExecute()
    {
        var window = Application.Current?.MainWindow;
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
        Application.Current.Shutdown();
    }

    public async void FetchExecute()
    {
        // Manual refresh from the (debug) fetch button: skip the grace window.
        await FetchNowPlayingAsync(isManualAction: true);
    }

    public async Task SaveConfigAsync()
    {
        await SyncConfigFromInputs().SaveAsync();
        StatusText = "Config saved";
    }

    private async void SaveConfigExecute()
    {
        await SaveConfigAsync();
    }

    public async Task LoadConfigAsync()
    {
        _config = await AppConfig.LoadAsync();
        ServerUrlText = _config.ServerUrl;
        ApiKeyText = _config.ApiKey;
        UserIdText = _config.UserId;
        StatusText = "Config loaded";
        Progress = 0;
    }

    public void ToggleLyricsPane()
    {
        _lyrics.TogglePane();
    }

    public Task RefreshQueueAsync()
    {
        return _queue.RefreshAsync(SyncConfigFromInputs(), sessionId => _activeSessionId = sessionId);
    }

    public void OnLoaded()
    {
        StartupLogger.Log("MainViewModel.OnLoaded: start");
        StartPlaybackTimer();
        StartupLogger.Log("MainViewModel.OnLoaded: complete");
    }

    public void OnClosed()
    {
        StopPlaybackTimer();
        _trayBalloons.Stop();
        _lyrics.StopTimer();
    }

    private AppConfig SyncConfigFromInputs()
    {
        _config.ServerUrl = ServerUrlText.Trim();
        _config.ApiKey = ApiKeyText.Trim();
        _config.UserId = UserIdText.Trim();
        return _config;
    }

    private void SyncLyricsPlaybackState()
    {
        _lyrics.UpdatePlaybackState(_hasPlayback, _isPaused, _currentRunTimeTicks);
    }

    /// <summary>
    /// Applies the paused flag carried by a session snapshot, but only when that
    /// snapshot is newer than the one the current value came from.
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
            var freezeAt = _lyrics.CaptureFreezePositionTicks();
            IsPaused = paused;
            _lyrics.AnchorClock(freezeAt);
            return;
        }

        IsPaused = paused;
    }

    /// <summary>
    /// Publishes the server's transcoding state for the current track.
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

    private async Task FetchNowPlayingAsync(bool isManualAction = false)
    {
        if (_isFetching)
        {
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
            var config = SyncConfigFromInputs();
            var session = await _jellyfinService.FetchActiveSessionAsync(config);
            var sessionReadUtc = DateTime.UtcNow;
            var nowPlaying = session?.NowPlayingItem;
            // Don't clear _currentItemId before the grace check below, so the probe
            // can keep detecting playbackEnded until the grace window expires.
            _activeSessionId = session?.Id;
            _queue.CaptureSnapshot(session, _currentItemId, () => _ = RefreshQueueAsync());
            ApplyPlayState(session?.PlayState?.IsPaused, sessionReadUtc);

            if (nowPlaying is null)
            {
                var now = DateTime.UtcNow;
                if (!isManualAction && now - _lastPlaybackSeenUtc < TimeSpan.FromSeconds(6))
                {
                    StatusText = "Waiting for update...";
                    return;
                }

                TitleText = "(no active playback)";
                HasPlayback = false;
                IsPaused = false;
                _trayBalloons.CancelPending();
                ArtistText = string.Empty;
                AlbumText = string.Empty;
                AlbumArtSource = null;
                _currentItemId = null;
                _lyrics.Clear();
                IsFavorite = false;
                _currentRunTimeTicks = 0;
                _currentPositionTicks = 0;
                _localRunTimeTicks = 0;
                _localPositionTicks = 0;
                SyncLyricsPlaybackState();
                Progress = 0;
                UpdateProgressRing();
                _trayIconService.UpdateTrayNowPlayingText("RoundSound Mimic", string.Empty);
                StatusText = "No active session";
                PlayCountText = "";
                FormatText = "";
                ApplyTranscoding(null);
                _lastPlaybackSeenUtc = DateTime.MinValue;
                _queue.Clear();
                return;
            }

            _currentItemId = nowPlaying.Id;
            _currentRunTimeTicks = nowPlaying.RunTimeTicks ?? 0;
            _currentPositionTicks = session?.PlayState?.PositionTicks ?? 0;
            _localRunTimeTicks = _currentRunTimeTicks;
            _localPositionTicks = Math.Min(_currentPositionTicks, Math.Max(0, _currentRunTimeTicks));
            _currentPositionTicks = _localPositionTicks;

            SyncLyricsPlaybackState();
            _lyrics.BeginForItem(nowPlaying.Id, config, _currentPositionTicks);
            _lyrics.AnchorClock(_currentPositionTicks);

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
            _trayIconService.UpdateTrayNowPlayingText(title, artists);

            var artworkKey = BuildArtworkKey(nowPlaying);
            FormatText = nowPlaying.MediaStreams?.FirstOrDefault(s => s.Type == "Audio")?.Codec?.ToUpperInvariant()
                         ?? nowPlaying.Container?.ToUpperInvariant()
                         ?? "";
            ApplyTranscoding(session);

            // Publish transport UI before artwork download and user-data round-trip.
            Progress = GetProgress(session);
            UpdateProgressRing();

            _ = RefreshSystemVolumeAsync();

            var artworkTask = LoadAlbumArtAsync(config, nowPlaying);
            var userDataTask = string.IsNullOrWhiteSpace(nowPlaying.Id)
                ? Task.CompletedTask
                : _jellyfinService.FetchItemWithUserDataAsync(config, nowPlaying.Id);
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

            _trayBalloons.Schedule(artworkKey, title, artists);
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
            SyncLyricsPlaybackState();
            Progress = 0;
            UpdateProgressRing();
            _trayIconService.UpdateTrayNowPlayingText("RoundSound Mimic", string.Empty);
            StatusText = ex.Message;
            _lyrics.Clear();
        }
    }

    private async Task<JellyfinSession?> PeekSessionSnapshotAsync()
    {
        try
        {
            return await _jellyfinService.FetchActiveSessionAsync(SyncConfigFromInputs()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            TryLog("PeekSessionSnapshotAsync", ex);
            return null;
        }
    }

    private async Task LoadAlbumArtAsync(AppConfig config, JellyfinNowPlayingItem item)
    {
        var bytes = await _jellyfinService.GetArtworkBytesAsync(config, item).ConfigureAwait(true);
        if (bytes is null || bytes.Length == 0)
        {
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
            _trayIconService.UpdateTrayIcon(image);
        }
        catch
        {
            StatusText = "Artwork load failed";
        }
    }

    private static double GetProgress(JellyfinSession? session)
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
        return time.TotalHours >= 1
            ? time.ToString("h\\:mm\\:ss")
            : time.ToString("m\\:ss");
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

    private async Task SendPlaybackCommandAsync(string command)
    {
        var config = SyncConfigFromInputs();
        var sessionId = await EnsureActiveSessionIdAsync();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            StatusText = "No active session";
            return;
        }

        var ok = await _jellyfinService.SendPlaybackCommandAsync(config, command, sessionId);
        StatusText = ok ? $"Command sent: {command}" : "Command failed";
    }

    private async Task DoSeekAsync(double percent)
    {
        if (_currentRunTimeTicks <= 0)
        {
            return;
        }

        var config = SyncConfigFromInputs();
        var sessionId = await EnsureActiveSessionIdAsync();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            StatusText = "No active session";
            return;
        }

        var ticks = (long)(Math.Clamp(percent, 0, 100) / 100.0 * _currentRunTimeTicks);
        var ok = await _jellyfinService.SeekAsync(config, sessionId, ticks);
        if (ok)
        {
            StatusText = "Seeked";
            _localPositionTicks = ticks;
            _localRunTimeTicks = _currentRunTimeTicks;
            _currentPositionTicks = _localPositionTicks;
            _lyrics.AnchorClock(_currentPositionTicks);
            Progress = _localRunTimeTicks > 0 ? Math.Clamp(_localPositionTicks / (double)_localRunTimeTicks, 0, 1) : 0;
            UpdateProgressRing();
        }
        else
        {
            StatusText = "Seek failed";
        }
    }

    private async Task RefreshSystemVolumeAsync()
    {
        var result = await _volumeService.GetVolumeAsync().ConfigureAwait(true);
        if (result is var (currentVolume, currentMuted) &&
            DateTime.UtcNow - _lastManualVolumeChangeUtc > TimeSpan.FromSeconds(2))
        {
            _isUpdatingVolume = true;
            Volume = currentVolume;
            _isUpdatingVolume = false;
            IsMuted = currentMuted;
        }
    }

    private async void JumpToQueueItemExecute(QueueEntry entry)
    {
        if (!_queue.TryResolveJumpTarget(entry, out var ids, out var index))
        {
            return;
        }

        var config = SyncConfigFromInputs();
        var sessionId = await EnsureActiveSessionIdAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            QueueStatusText = "No active session to control.";
            return;
        }

        QueueStatusText = $"Jumping to {entry.Title}...";
        var sent = await _jellyfinService.PlayQueueItemAsync(config, sessionId, ids, index).ConfigureAwait(true);
        if (!sent)
        {
            QueueStatusText = "Could not jump to that track.";
            return;
        }

        await RefreshAfterCommandAsync(expectPlayStateChange: false).ConfigureAwait(true);
        await RefreshQueueAsync().ConfigureAwait(true);
    }

    private async Task<string?> EnsureActiveSessionIdAsync()
    {
        if (!string.IsNullOrWhiteSpace(_activeSessionId))
        {
            return _activeSessionId;
        }

        try
        {
            var session = await _jellyfinService.FetchActiveSessionAsync(SyncConfigFromInputs());
            _activeSessionId = session?.Id;
            _queue.CaptureSnapshot(session, _currentItemId, () => _ = RefreshQueueAsync());
            ApplyPlayState(session?.PlayState?.IsPaused, DateTime.UtcNow);
            return _activeSessionId;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            return null;
        }
    }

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
            var positionRewound = serverPositionTicks.HasValue && previousPositionTicks > 0 &&
                                  serverPositionTicks.Value < previousPositionTicks - TimeSpan.FromSeconds(2).Ticks;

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

        var detected = detectedUtc == DateTime.MinValue
            ? "not seen (timeout)"
            : $"{(detectedUtc - commandSentUtc).TotalMilliseconds:0} ms";
        StartupLogger.Log(
            $"Transport refresh: change detected after {detected}, UI refreshed after {(DateTime.UtcNow - commandSentUtc).TotalMilliseconds:0} ms " +
            $"(item {previousItemId ?? "-"} -> {_currentItemId ?? "-"}, paused {previousIsPaused} -> {IsPaused})");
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

    private async void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        await ProbeNowPlayingAsync();
    }

    private async Task ProbeNowPlayingAsync()
    {
        try
        {
            var session = await _jellyfinService.FetchActiveSessionAsync(SyncConfigFromInputs()).ConfigureAwait(true);
            var sessionReadUtc = DateTime.UtcNow;
            var nowPlaying = session?.NowPlayingItem;
            var serverItemId = nowPlaying?.Id;
            _queue.CaptureSnapshot(session, _currentItemId, () => _ = RefreshQueueAsync());

            var itemChanged = !string.Equals(serverItemId, _currentItemId, StringComparison.OrdinalIgnoreCase);
            var playbackStarted = nowPlaying is not null && _currentItemId is null;
            var playbackEnded = nowPlaying is null && _currentItemId is not null;

            if ((itemChanged || playbackStarted || playbackEnded) && !_isFetching)
            {
                await FetchNowPlayingAsync();
                return;
            }

            if (nowPlaying is not null)
            {
                ApplyPlayState(session?.PlayState?.IsPaused, sessionReadUtc);
                ApplyTranscoding(session);

                if (!itemChanged)
                {
                    _currentRunTimeTicks = nowPlaying.RunTimeTicks ?? _currentRunTimeTicks;
                    _currentPositionTicks = session?.PlayState?.PositionTicks ?? 0;
                    SyncLyricsPlaybackState();
                    _lyrics.AnchorClock(_currentPositionTicks);
                    Progress = GetProgress(session);
                    UpdateProgressRing();
                }
            }
        }
        catch (Exception ex)
        {
            TryLog("ProbeNowPlayingAsync", ex);
        }
    }

    private static void TryLog(string tag, Exception ex)
    {
        StartupLogger.Log($"{tag}: {ex}");
    }
}
