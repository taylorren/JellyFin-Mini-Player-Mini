using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RoundSoundMimic.Services;

namespace RoundSoundMimic;

public sealed class QueueEntry
{
    public string? Id { get; init; }
    public string? PlaylistItemId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }
}

/// <summary>
/// Owns session queue snapshots, item metadata caching, and queue-jump preparation
/// for the queue popup.
/// </summary>
public sealed class QueueController : ObservableObject
{
    private readonly IJellyfinService _jellyfinService;
    private readonly Action<string, Exception> _logError;
    private readonly Dictionary<string, JellyfinNowPlayingItem> _metadataCache = new(StringComparer.OrdinalIgnoreCase);

    private List<QueueEntry> _queueItems = new();
    private List<JellyfinQueueItem> _sessionQueue = new();
    private string? _currentPlaylistItemId;
    private string _lastQueueSignature = string.Empty;
    private string _queueStatusText = "Open the queue while a track is playing.";
    private bool _isQueueLoading;

    public QueueController(IJellyfinService jellyfinService, Action<string, Exception>? logError = null)
    {
        _jellyfinService = jellyfinService ?? throw new ArgumentNullException(nameof(jellyfinService));
        _logError = logError ?? ((_, _) => { });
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

    /// <summary>
    /// Reloads the queue popup. The session snapshot supplies the queue order and
    /// the current entry; the bulk item lookup supplies titles/artists for entries
    /// that are not cached yet.
    /// </summary>
    public async Task RefreshAsync(AppConfig config, Action<string?> onSessionIdObserved)
    {
        if (_isQueueLoading)
        {
            return;
        }

        _isQueueLoading = true;
        QueueStatusText = "Loading queue...";

        try
        {
            var session = await _jellyfinService.FetchActiveSessionAsync(config).ConfigureAwait(true);
            if (session is null || session.NowPlayingItem is null)
            {
                QueueItems = new List<QueueEntry>();
                QueueStatusText = "Nothing is playing.";
                return;
            }

            onSessionIdObserved(session.Id);
            CaptureSnapshot(session, session.NowPlayingItem.Id);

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
            var missing = ids.Where(id => !_metadataCache.ContainsKey(id)).ToList();

            if (missing.Count > 0)
            {
                var fetched = await _jellyfinService.FetchItemsAsync(config, missing).ConfigureAwait(true);
                foreach (var item in fetched)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id))
                    {
                        _metadataCache[item.Id] = item;
                    }
                }
            }

            RebuildItems(session.NowPlayingItem.Id);
            QueueStatusText = _queueItems.Count == 0 ? "The queue is empty." : string.Empty;
        }
        catch (Exception ex)
        {
            _logError("RefreshQueueAsync", ex);
            QueueStatusText = "Could not load the queue.";
        }
        finally
        {
            _isQueueLoading = false;
        }
    }

    /// <summary>Stores the queue portion of a session snapshot without touching the UI.</summary>
    public bool CaptureSnapshot(JellyfinSession? session, string? currentItemId, Action? requestMetadataRefresh = null)
    {
        if (session is null)
        {
            return false;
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
        if (IsQueueOpen && BuildSignature(currentItemId) != _lastQueueSignature)
        {
            RebuildItems(currentItemId);
            if (_sessionQueue.Any(q =>
                    !string.IsNullOrWhiteSpace(q.Id) && !_metadataCache.ContainsKey(q.Id)))
            {
                requestMetadataRefresh?.Invoke();
            }

            return true;
        }

        return false;
    }

    public void Clear()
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

    public bool TryResolveJumpTarget(QueueEntry? entry, out List<string> itemIds, out int index)
    {
        itemIds = new List<string>();
        index = -1;

        if (entry is null || _sessionQueue.Count == 0)
        {
            return false;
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
                return false;
            }

            ids.Add(queued.Id);
        }

        var resolvedIndex = -1;
        if (!string.IsNullOrWhiteSpace(entry.PlaylistItemId))
        {
            resolvedIndex = _sessionQueue.FindIndex(q =>
                string.Equals(q.PlaylistItemId, entry.PlaylistItemId, StringComparison.OrdinalIgnoreCase));
        }

        if (resolvedIndex < 0 && !string.IsNullOrWhiteSpace(entry.Id))
        {
            resolvedIndex = _sessionQueue.FindIndex(q =>
                string.Equals(q.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
        }

        if (resolvedIndex < 0 || resolvedIndex >= ids.Count)
        {
            QueueStatusText = "That track is no longer in the queue.";
            return false;
        }

        itemIds = ids;
        index = resolvedIndex;
        return true;
    }

    private void RebuildItems(string? currentItemId)
    {
        var entries = new List<QueueEntry>(_sessionQueue.Count);
        for (var i = 0; i < _sessionQueue.Count; i++)
        {
            var queued = _sessionQueue[i];
            if (string.IsNullOrWhiteSpace(queued.Id))
            {
                continue;
            }

            _metadataCache.TryGetValue(queued.Id, out var metadata);
            var subtitle = metadata?.Artists?.Count > 0
                ? string.Join(", ", metadata.Artists)
                : metadata?.Album ?? string.Empty;
            var isCurrent = !string.IsNullOrWhiteSpace(_currentPlaylistItemId)
                ? string.Equals(queued.PlaylistItemId, _currentPlaylistItemId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(queued.Id, currentItemId, StringComparison.OrdinalIgnoreCase);

            entries.Add(new QueueEntry
            {
                Id = queued.Id,
                PlaylistItemId = queued.PlaylistItemId,
                Title = metadata?.Name ?? "Loading...",
                Subtitle = subtitle,
                IsCurrent = isCurrent
            });
        }

        _lastQueueSignature = BuildSignature(currentItemId);
        QueueItems = entries;
    }

    private string BuildSignature(string? currentItemId)
    {
        var parts = new List<string>(_sessionQueue.Count + 2)
        {
            currentItemId ?? string.Empty,
            _currentPlaylistItemId ?? string.Empty
        };
        foreach (var queued in _sessionQueue)
        {
            parts.Add($"{queued.Id}|{queued.PlaylistItemId}");
        }
        return string.Join(";", parts);
    }
}
