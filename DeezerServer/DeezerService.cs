using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DeezerServer
{
    internal static class DeezerService
    {
        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private static readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>();

        private static readonly Queue<string> _cacheInsertOrder = new Queue<string>();

        private static readonly Dictionary<string, Task<CacheEntry>> _queriesInProgress = new Dictionary<string, Task<CacheEntry>>();

        private static readonly object _cacheSync = new object();

        private const long MaxCacheBytes = 2 * 1024 * 1024;

        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

        private static long _currentCacheBytes = 0;

        public static async Task<(string Html, int StatusCode)> SearchToHtmlAsync(string query, int requestId)
        {
            string cacheKey = BuildCacheKey(query);

            Task<CacheEntry>? loadingTask;
            bool startedLoading = false;

            lock (_cacheSync)
            {
                RemoveExpiredCacheItems(requestId);

                if (_cache.TryGetValue(cacheKey, out CacheEntry? cachedItem))
                {
                    Logger.Info($"Request {requestId} CACHE HIT: {cacheKey}");
                    ServerStats.CacheHit();

                    return (cachedItem.Html, cachedItem.StatusCode);
                }

                if (_queriesInProgress.TryGetValue(cacheKey, out loadingTask))
                {
                    Logger.Info($"Request {requestId} waits because query is already being loaded: {cacheKey}");
                    ServerStats.WaitingForResult();
                }
                else
                {
                    Logger.Info($"Request {requestId} CACHE MISS: {cacheKey}");
                    ServerStats.CacheMiss();
                    Logger.Info($"Request {requestId} starts loading result: {cacheKey}");

                    loadingTask = LoadAndCacheAsync(cacheKey, query, requestId);
                    _queriesInProgress[cacheKey] = loadingTask;
                    startedLoading = true;
                }
            }

            CacheEntry entry = await loadingTask;

            if (!startedLoading)
            {
                Logger.Info($"Request {requestId} received result from existing task: {cacheKey}");
            }

            return (entry.Html, entry.StatusCode);
        }

        private static async Task<CacheEntry> LoadAndCacheAsync(string cacheKey, string query, int requestId)
        {
            try
            {
                Logger.Info($"Request {requestId} FETCH START: {cacheKey}");

                ServerStats.DeezerCall();

                string json = await CallDeezerAsync(query);

                var result = ConvertJsonToHtml(json, query);

                CacheEntry entry;

                lock (_cacheSync)
                {
                    entry = StoreInCache(cacheKey, result.Html, result.StatusCode, requestId);
                }

                Logger.Info($"Request {requestId} FETCH SUCCESS: {cacheKey}");

                return entry;
            }
            catch
            {
                ServerStats.Error();

                Logger.Error($"Request {requestId} FETCH FAILED: {cacheKey}");

                throw;
            }
            finally
            {
                lock (_cacheSync)
                {
                    _queriesInProgress.Remove(cacheKey);
                }
            }
        }

        private static CacheEntry StoreInCache(string cacheKey, string html, int statusCode, int requestId)
        {
            long itemSize = Encoding.UTF8.GetByteCount(html);

            CacheEntry newItem = new CacheEntry
            {
                Html = html,
                StatusCode = statusCode,
                SizeBytes = itemSize,
                CreatedAt = DateTime.UtcNow
            };

            if (itemSize > MaxCacheBytes)
            {
                Logger.Info(
                    $"Request {requestId} result too large for cache: {cacheKey}, size = {itemSize} B"
                );

                ServerStats.CacheEviction();

                return newItem;
            }

            if (_cache.TryGetValue(cacheKey, out CacheEntry? oldItem))
            {
                _currentCacheBytes -= oldItem.SizeBytes;
                _cache.Remove(cacheKey);
                RemoveKeyFromCacheInsertOrder(cacheKey);
            }

            while (_currentCacheBytes + itemSize > MaxCacheBytes && _cacheInsertOrder.Count > 0)
            {
                string oldestKey = _cacheInsertOrder.Dequeue();

                if (_cache.TryGetValue(oldestKey, out CacheEntry? oldestItem))
                {
                    _cache.Remove(oldestKey);
                    _currentCacheBytes -= oldestItem.SizeBytes;

                    Logger.Info(
                        $"CACHE EVICT FIFO: {oldestKey}, freed {oldestItem.SizeBytes} B"
                    );
                }
            }

            _cache[cacheKey] = newItem;

            _cacheInsertOrder.Enqueue(cacheKey);
            _currentCacheBytes += itemSize;

            Logger.Info(
                $"Request {requestId} CACHE STORED: {cacheKey}, size = {itemSize} B, total = {_currentCacheBytes} B"
            );

            ServerStats.SetCacheState(_cache.Count, _currentCacheBytes);

            return newItem;
        }

        private static void RemoveExpiredCacheItems(int requestId)
        {
            List<string> expiredKeys = new List<string>();

            foreach (var item in _cache)
            {
                if (IsExpired(item.Value))
                {
                    expiredKeys.Add(item.Key);
                }
            }

            foreach (string expiredKey in expiredKeys)
            {
                CacheEntry expiredItem = _cache[expiredKey];

                _cache.Remove(expiredKey);
                RemoveKeyFromCacheInsertOrder(expiredKey);
                _currentCacheBytes -= expiredItem.SizeBytes;

                ServerStats.CacheEviction();

                Logger.Info($"Request {requestId} CACHE EXPIRED: {expiredKey}");
            }

            if (expiredKeys.Count > 0)
            {
                ServerStats.SetCacheState(_cache.Count, _currentCacheBytes);
            }
        }

        private static void RemoveKeyFromCacheInsertOrder(string keyToRemove)
        {
            int count = _cacheInsertOrder.Count;

            for (int i = 0; i < count; i++)
            {
                string key = _cacheInsertOrder.Dequeue();

                if (key != keyToRemove)
                {
                    _cacheInsertOrder.Enqueue(key);
                }
            }
        }

        private static bool IsExpired(CacheEntry entry)
        {
            return DateTime.UtcNow - entry.CreatedAt >= CacheTtl;
        }

        private static string BuildCacheKey(string query)
        {
            return query.Trim().ToLowerInvariant();
        }

        private static async Task<string> CallDeezerAsync(string query)
        {
            string encodedQuery = Uri.EscapeDataString(query);
            string deezerUrl = "https://api.deezer.com/search?q=" + encodedQuery;

            return await _httpClient.GetStringAsync(deezerUrl);
        }

        private static (string Html, int StatusCode) ConvertJsonToHtml(string json, string query)
        {
            using JsonDocument document = JsonDocument.Parse(json);

            JsonElement root = document.RootElement;

            if (!root.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return (
                    "<h1>Greška</h1><p>Deezer API nije vratio očekivani format odgovora.</p>",
                    500
                );
            }

            if (data.GetArrayLength() == 0)
            {
                string noResultsHtml = $"""
                    <html>
                    <body>
                        <h1>Nema rezultata</h1>
                        <p>Nema rezultata za: <b>{WebUtility.HtmlEncode(query)}</b></p>
                    </body>
                    </html>
                    """;

                return (noResultsHtml, 404);
            }

            StringBuilder html = new StringBuilder();

            html.Append("""
                <html>
                <head>
                    <meta charset="utf-8">
                    <title>Deezer rezultati</title>
                </head>
                <body>
                """);

            html.Append("<h1>Rezultati za: ");
            html.Append(WebUtility.HtmlEncode(query));
            html.Append("</h1>");

            html.Append("<ul>");

            int resultCount = 0;

            foreach (JsonElement track in data.EnumerateArray())
            {
                if (resultCount >= 10)
                {
                    break;
                }

                string title = ReadString(track, "title", "Nepoznata pesma");

                string artist = "Nepoznat izvođač";
                if (track.TryGetProperty("artist", out JsonElement artistElement))
                {
                    artist = ReadString(artistElement, "name", "Nepoznat izvođač");
                }

                string album = "Nepoznat album";
                if (track.TryGetProperty("album", out JsonElement albumElement))
                {
                    album = ReadString(albumElement, "title", "Nepoznat album");
                }

                string link = ReadString(track, "link", "");

                html.Append("<li>");
                html.Append("<b>");
                html.Append(WebUtility.HtmlEncode(title));
                html.Append("</b>");

                html.Append(" - ");
                html.Append(WebUtility.HtmlEncode(artist));

                html.Append(" | Album: ");
                html.Append(WebUtility.HtmlEncode(album));

                if (!string.IsNullOrWhiteSpace(link))
                {
                    html.Append(" | ");
                    html.Append("<a href=\"");
                    html.Append(WebUtility.HtmlEncode(link));
                    html.Append("\" target=\"_blank\">Otvori na Deezer-u</a>");
                }

                html.Append("</li>");

                resultCount++;
            }

            html.Append("</ul>");
            html.Append("</body></html>");

            return (html.ToString(), 200);
        }

        private static string ReadString(JsonElement element, string propertyName, string fallback)
        {
            if (!element.TryGetProperty(propertyName, out JsonElement property))
            {
                return fallback;
            }

            string? value = property.GetString();

            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
    }
}