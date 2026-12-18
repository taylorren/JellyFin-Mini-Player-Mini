using System.Collections.Generic;
using System.Threading.Tasks;

namespace RoundSoundMimic.Services
{
    public interface IJellyfinService
    {
        Task<JellyfinSession?> FetchActiveSessionAsync(AppConfig config);
        Task<byte[]?> GetArtworkBytesAsync(AppConfig config, JellyfinNowPlayingItem item);
        Task<bool> SendPlaybackCommandAsync(AppConfig config, string command, string sessionId);
        Task<JellyfinNowPlayingItem?> FetchItemWithUserDataAsync(AppConfig config, string itemId);
        Task<List<JellyfinNowPlayingItem>> FetchItemsAsync(AppConfig config, IReadOnlyList<string> itemIds);
        Task<bool> PlayQueueItemAsync(AppConfig config, string sessionId, IReadOnlyList<string> itemIds, int startIndex);
        Task<bool> SeekAsync(AppConfig config, string sessionId, long positionTicks);
        Task<bool> SetFavoriteAsync(AppConfig config, string itemId, bool isFavorite);

        /// <summary>
        /// Fetches the lyric sheet for an item. Returns null when the server has no
        /// lyrics for it (404), when the request fails, or when the response is empty.
        /// </summary>
        Task<JellyfinLyricDto?> GetLyricsAsync(AppConfig config, string itemId);
    }
}
