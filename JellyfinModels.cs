using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RoundSoundMimic;

public sealed class JellyfinSession
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    [JsonPropertyName("UserId")]
    public string? UserId { get; set; }

    [JsonPropertyName("NowPlayingItem")]
    public JellyfinNowPlayingItem? NowPlayingItem { get; set; }

    [JsonPropertyName("PlayState")]
    public JellyfinPlayState? PlayState { get; set; }

    /// <summary>
    /// Some clients (notably Jellyfin Media Player) put the queue on the session
    /// root instead of inside PlayState. Both shapes are read.
    /// </summary>
    [JsonPropertyName("NowPlayingQueue")]
    public List<JellyfinQueueItem>? NowPlayingQueue { get; set; }

    [JsonPropertyName("PlaylistItemId")]
    public string? PlaylistItemId { get; set; }

    /// <summary>
    /// Present only while the server is transcoding/remuxing. The reasons are
    /// reported here on the session, not on NowPlayingItem.
    /// </summary>
    [JsonPropertyName("TranscodingInfo")]
    public JellyfinTranscodingInfo? TranscodingInfo { get; set; }

    /// <summary>
    /// UTC timestamp of the most recent activity reported by the client for this
    /// session. Used to pick the session that is actually playing when several
    /// sessions have a NowPlayingItem at the same time.
    /// </summary>
    [JsonPropertyName("LastActivityDate")]
    public DateTime? LastActivityDate { get; set; }
}

public sealed class JellyfinPlayState
{
    [JsonPropertyName("PositionTicks")]
    public long? PositionTicks { get; set; }

    [JsonPropertyName("IsPaused")]
    public bool? IsPaused { get; set; }

    [JsonPropertyName("VolumeLevel")]
    public int? VolumeLevel { get; set; }

    [JsonPropertyName("IsMuted")]
    public bool? IsMuted { get; set; }

    [JsonPropertyName("PlaylistItemId")]
    public string? PlaylistItemId { get; set; }

    /// <summary>The client-reported play queue. Jellyfin only includes the ids.</summary>
    [JsonPropertyName("NowPlayingQueue")]
    public List<JellyfinQueueItem>? NowPlayingQueue { get; set; }
}

public sealed class JellyfinQueueItem
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    [JsonPropertyName("PlaylistItemId")]
    public string? PlaylistItemId { get; set; }
}

public sealed class JellyfinTranscodingInfo
{
    [JsonPropertyName("AudioCodec")]
    public string? AudioCodec { get; set; }

    [JsonPropertyName("IsAudioDirect")]
    public bool? IsAudioDirect { get; set; }

    [JsonPropertyName("TranscodeReasons")]
    public List<string>? TranscodeReasons { get; set; }
}

public sealed class JellyfinNowPlayingItem
{
    [JsonPropertyName("Id")]
    public string? Id { get; set; }

    [JsonPropertyName("PrimaryImageTag")]
    public string? PrimaryImageTag { get; set; }

    [JsonPropertyName("AlbumId")]
    public string? AlbumId { get; set; }

    [JsonPropertyName("AlbumPrimaryImageTag")]
    public string? AlbumPrimaryImageTag { get; set; }

    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    [JsonPropertyName("RunTimeTicks")]
    public long? RunTimeTicks { get; set; }

    [JsonPropertyName("Album")]
    public string? Album { get; set; }

    [JsonPropertyName("Artists")]
    public List<string>? Artists { get; set; }

    [JsonPropertyName("Container")]
    public string? Container { get; set; }

    [JsonPropertyName("MediaStreams")]
    public List<JellyfinMediaStream>? MediaStreams { get; set; }

    [JsonPropertyName("UserData")]
    public JellyfinUserData? UserData { get; set; }
}

public sealed class JellyfinMediaStream
{
    [JsonPropertyName("Type")]
    public string? Type { get; set; }

    [JsonPropertyName("Codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("Index")]
    public int? Index { get; set; }
}

public sealed class JellyfinUserData
{
    [JsonPropertyName("PlayCount")]
    public int? PlayCount { get; set; }

    [JsonPropertyName("IsFavorite")]
    public bool? IsFavorite { get; set; }
}

public sealed class JellyfinItemsResult
{
    [JsonPropertyName("Items")]
    public List<JellyfinNowPlayingItem>? Items { get; set; }
}
