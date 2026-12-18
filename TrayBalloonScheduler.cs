using System;
using System.Windows.Threading;
using RoundSoundMimic.Services;

namespace RoundSoundMimic;

/// <summary>
/// Debounces and rate-limits tray balloon notifications so rapid Next/Prev bursts
/// collapse into a single toast for the track the user settles on.
/// </summary>
public sealed class TrayBalloonScheduler
{
    /// <summary>How long a track must stay current before its tray balloon is shown.</summary>
    private const int BalloonSettleMs = 1500;

    /// <summary>Minimum spacing between tray balloons (guards against bursts).</summary>
    private const int BalloonMinIntervalMs = 5000;

    private readonly ITrayIconService _trayIconService;
    private DispatcherTimer? _balloonTimer;
    private string? _lastNotifiedTrackKey;
    private string? _pendingBalloonKey;
    private string _pendingBalloonTitle = string.Empty;
    private string _pendingBalloonArtists = string.Empty;
    private DateTime _lastBalloonShownUtc = DateTime.MinValue;

    public TrayBalloonScheduler(ITrayIconService trayIconService)
    {
        _trayIconService = trayIconService ?? throw new ArgumentNullException(nameof(trayIconService));
    }

    /// <summary>
    /// Queues a tray balloon for a newly-seen track. The balloon is only raised
    /// after the track has stayed current for <see cref="BalloonSettleMs"/> ms.
    /// </summary>
    public void Schedule(string trackKey, string title, string artists)
    {
        if (string.Equals(trackKey, _lastNotifiedTrackKey, StringComparison.Ordinal))
        {
            return;
        }

        // A newer track supersedes any pending balloon.
        _pendingBalloonKey = trackKey;
        _pendingBalloonTitle = title;
        _pendingBalloonArtists = artists;

        if (_balloonTimer is null)
        {
            _balloonTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BalloonSettleMs) };
            _balloonTimer.Tick += (_, _) => Flush();
        }

        _balloonTimer.Stop();
        _balloonTimer.Start();
    }

    public void CancelPending()
    {
        _pendingBalloonKey = null;
        _balloonTimer?.Stop();
    }

    /// <summary>
    /// Clears any pending notification and forgets the last announced track so
    /// replaying the same track after an idle period raises a new balloon.
    /// </summary>
    public void Reset()
    {
        CancelPending();
        _lastNotifiedTrackKey = null;
    }

    public void Stop()
    {
        _balloonTimer?.Stop();
    }

    private void Flush()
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
        _trayIconService.ShowTrayBalloon(title, artists);
    }
}
