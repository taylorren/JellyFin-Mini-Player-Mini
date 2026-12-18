using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace RoundSoundMimic.Services
{
    public class JellyfinService : IJellyfinService
    {
        private static readonly HttpClient Http = new();

        /// <summary>
        /// Jellyfin 12+ requires an <c>Authorization</c> header carrying a MediaBrowser
        /// authentication string (older releases accepted the <c>X-Emby-Token</c> header).
        /// </summary>
        private static string BuildAuthorizationHeader(AppConfig config)
        {
            return $"MediaBrowser Client=\"RoundSoundMimic\", Device=\"PC\", DeviceId=\"roundsound-mimic-device\", Version=\"1.0\", Token=\"{config.ApiKey}\"";
        }

        public async Task<JellyfinSession?> FetchActiveSessionAsync(AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.ApiKey))
            {
                return null;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/Sessions?ActiveWithinSeconds=120";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var sessions = JsonSerializer.Deserialize<List<JellyfinSession>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new List<JellyfinSession>();

            // The server returns sessions in arbitrary order. When more than one
            // session reports a NowPlayingItem (e.g. a paused browser tab plus the
            // phone that is really playing), picking the first one makes the widget
            // show cover/title/artist of the WRONG session. The session that is
            // actually playing is the most recently active one, and an actively
            // playing session outranks a paused one.
            IEnumerable<JellyfinSession> candidates = sessions.Where(s =>
                s.NowPlayingItem is not null &&
                (string.IsNullOrWhiteSpace(config.UserId) ||
                 string.Equals(s.UserId, config.UserId, StringComparison.OrdinalIgnoreCase)));

            var session = candidates
                .OrderByDescending(s => s.PlayState?.IsPaused == false)
                .ThenByDescending(s => s.LastActivityDate ?? DateTime.MinValue)
                .FirstOrDefault();

            return session;
        }

        public async Task<byte[]?> GetArtworkBytesAsync(AppConfig config, JellyfinNowPlayingItem item)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl)) return null;

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var candidateRequests = new List<string>();

            if (!string.IsNullOrWhiteSpace(item.Id))
            {
                var tag = string.IsNullOrWhiteSpace(item.PrimaryImageTag) ? string.Empty : $"&tag={Uri.EscapeDataString(item.PrimaryImageTag)}";
                candidateRequests.Add($"{baseUrl}/Items/{item.Id}/Images/Primary?maxWidth=600&maxHeight=600&quality=100{tag}");
            }

            if (!string.IsNullOrWhiteSpace(item.AlbumId))
            {
                var tag = string.IsNullOrWhiteSpace(item.AlbumPrimaryImageTag) ? string.Empty : $"&tag={Uri.EscapeDataString(item.AlbumPrimaryImageTag)}";
                candidateRequests.Add($"{baseUrl}/Items/{item.AlbumId}/Images/Primary?maxWidth=600&maxHeight=600&quality=100{tag}");
            }

            foreach (var url in candidateRequests)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Add("Authorization", BuildAuthorizationHeader(config));
                    using var response = await Http.SendAsync(request).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;
                    return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
                catch
                {
                    // try next
                }
            }

            return null;
        }

        public async Task<bool> SendPlaybackCommandAsync(AppConfig config, string command, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(sessionId)) return false;

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/Sessions/{sessionId}/Playing/{command}";

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }

        public async Task<JellyfinNowPlayingItem?> FetchItemWithUserDataAsync(AppConfig config, string itemId)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.ApiKey) || string.IsNullOrWhiteSpace(itemId))
            {
                return null;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/Items/{itemId}?enableUserData=true";
            if (!string.IsNullOrWhiteSpace(config.UserId))
            {
                url += $"&userId={config.UserId}";
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var item = JsonSerializer.Deserialize<JellyfinNowPlayingItem>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return item;
        }

        /// <summary>
        /// Bulk-fetches the display metadata for a set of queue item ids. The ids are
        /// sent in batches so a very long queue does not exceed the server's URL limit.
        /// </summary>
        public async Task<List<JellyfinNowPlayingItem>> FetchItemsAsync(AppConfig config, IReadOnlyList<string> itemIds)
        {
            var items = new List<JellyfinNowPlayingItem>();
            if (itemIds.Count == 0 || string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.ApiKey))
            {
                return items;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            const int batchSize = 100;

            for (var offset = 0; offset < itemIds.Count; offset += batchSize)
            {
                var end = Math.Min(offset + batchSize, itemIds.Count);
                var batch = new List<string>(end - offset);
                for (var i = offset; i < end; i++)
                {
                    if (!string.IsNullOrWhiteSpace(itemIds[i]))
                    {
                        batch.Add(itemIds[i]);
                    }
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                var url = $"{baseUrl}/Items?ids={Uri.EscapeDataString(string.Join(",", batch))}&enableImages=false&enableUserData=false";
                if (!string.IsNullOrWhiteSpace(config.UserId))
                {
                    url += $"&userId={Uri.EscapeDataString(config.UserId)}";
                }

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Add("Authorization", BuildAuthorizationHeader(config));
                    using var response = await Http.SendAsync(request).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        continue;
                    }

                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var result = JsonSerializer.Deserialize<JellyfinItemsResult>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

                    if (result?.Items is { Count: > 0 } fetched)
                    {
                        items.AddRange(fetched);
                    }
                }
                catch
                {
                    // A failed metadata batch should not hide the rest of the queue.
                }
            }

            return items;
        }

        /// <summary>
        /// Jumps to an existing entry by asking the player to play the same queue
        /// starting at <paramref name="startIndex"/>. This is the mechanism Jellyfin
        /// clients use for remote queue jumps: the queue is re-sent with PlayNow and
        /// the target index. A queue longer than the server's request-line limit is
        /// sent as a leading PlayNow window plus PlayLast batches, which restores the
        /// tail in order. Jumps past the first window start the new queue at the
        /// target because PlayNow cannot be told to keep history it never received.
        /// </summary>
        public async Task<bool> PlayQueueItemAsync(AppConfig config, string sessionId, IReadOnlyList<string> itemIds, int startIndex)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(sessionId) || itemIds.Count == 0)
            {
                return false;
            }

            const int batchSize = 180;
            var index = Math.Clamp(startIndex, 0, itemIds.Count - 1);

            if (itemIds.Count <= batchSize)
            {
                return await SendPlayCommandCoreAsync(config, sessionId, "PlayNow", itemIds, index).ConfigureAwait(false);
            }

            var firstWindow = new List<string>(batchSize);
            int firstWindowStartIndex;
            int appendFrom;

            if (index < batchSize)
            {
                // Keep the beginning of the queue and the requested position, then
                // append the tail after PlayNow has started the track.
                firstWindowStartIndex = index;
                appendFrom = batchSize;
                for (var i = 0; i < batchSize; i++)
                {
                    firstWindow.Add(itemIds[i]);
                }
            }
            else
            {
                // The target is beyond the first window. Start a fresh queue at the
                // target and keep everything after it (history is unavailable here).
                firstWindowStartIndex = 0;
                appendFrom = Math.Min(index + batchSize, itemIds.Count);
                for (var i = index; i < appendFrom; i++)
                {
                    firstWindow.Add(itemIds[i]);
                }
            }

            if (!await SendPlayCommandCoreAsync(config, sessionId, "PlayNow", firstWindow, firstWindowStartIndex).ConfigureAwait(false))
            {
                return false;
            }

            // Give the target client a moment to install the new queue before the
            // trailing PlayLast batches arrive over its websocket.
            await Task.Delay(200).ConfigureAwait(false);

            for (var offset = appendFrom; offset < itemIds.Count; offset += batchSize)
            {
                var end = Math.Min(offset + batchSize, itemIds.Count);
                var tail = new List<string>(end - offset);
                for (var i = offset; i < end; i++)
                {
                    tail.Add(itemIds[i]);
                }

                // Playback already jumped; a failed tail only shortens the restored
                // queue, so do not report the whole jump as failed.
                if (!await SendPlayCommandCoreAsync(config, sessionId, "PlayLast", tail, null).ConfigureAwait(false))
                {
                    break;
                }
            }

            return true;
        }

        private static async Task<bool> SendPlayCommandCoreAsync(
            AppConfig config,
            string sessionId,
            string playCommand,
            IReadOnlyList<string> itemIds,
            int? startIndex)
        {
            if (itemIds.Count == 0)
            {
                return false;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var ids = Uri.EscapeDataString(string.Join(",", itemIds));
            var url = $"{baseUrl}/Sessions/{sessionId}/Playing?playCommand={playCommand}&itemIds={ids}";
            if (startIndex is int index)
            {
                url += $"&startIndex={Math.Max(0, index)}";
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Add("Authorization", BuildAuthorizationHeader(config));
                using var response = await Http.SendAsync(request).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> SeekAsync(AppConfig config, string sessionId, long positionTicks)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(sessionId)) return false;

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/Sessions/{sessionId}/Playing/Seek?seekPositionTicks={positionTicks}";

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }

        public async Task<bool> SetFavoriteAsync(AppConfig config, string itemId, bool isFavorite)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.ApiKey) || string.IsNullOrWhiteSpace(itemId))
            {
                return false;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/UserFavoriteItems/{itemId}";
            if (!string.IsNullOrWhiteSpace(config.UserId))
            {
                url += $"?userId={Uri.EscapeDataString(config.UserId)}";
            }

            var method = isFavorite ? HttpMethod.Post : HttpMethod.Delete;
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }

        /// <summary>
        /// Fetches the lyric sheet for an item. Lyrics live next to the audio file on
        /// the server (.lrc), so the server's own parser is the source of truth and no
        /// local file or LRC parsing is needed here. A 404 simply means the track has
        /// no lyric file, which is not an error.
        /// </summary>
        public async Task<JellyfinLyricDto?> GetLyricsAsync(AppConfig config, string itemId)
        {
            if (string.IsNullOrWhiteSpace(config.ServerUrl) ||
                string.IsNullOrWhiteSpace(config.ApiKey) ||
                string.IsNullOrWhiteSpace(itemId))
            {
                return null;
            }

            var baseUrl = config.ServerUrl.Trim().TrimEnd('/');
            var url = $"{baseUrl}/Audio/{Uri.EscapeDataString(itemId)}/Lyrics";

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Authorization", BuildAuthorizationHeader(config));

                using var response = await Http.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize<JellyfinLyricDto>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                // An empty lyric list is indistinguishable from "no lyrics" for the
                // caller, so normalise it here instead of in the view model.
                return dto?.Lyrics is { Count: > 0 } ? dto : null;
            }
            catch
            {
                // A lyric fetch must never disturb playback state.
                return null;
            }
        }
    }
}
