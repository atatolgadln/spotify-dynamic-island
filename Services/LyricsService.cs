using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Fetches time-synced lyrics from the free LRCLIB API with a two-level cache
/// (in-memory + lightweight JSON disk cache) so repeated tracks resolve in under a millisecond
/// without touching the network. When LRCLIB only has plain lyrics (or nothing), falls back to the
/// free, keyless NetEase Cloud Music synced LRC endpoints.
/// </summary>
public sealed class LyricsService
{
    private const string BaseUrl = "https://lrclib.net/api/";
    private const string NetEaseBaseUrl = "https://music.163.com/";
    private const string UserAgent = "SpotifyDynamicIsland/1.2.3";

    /// <summary>
    /// Browser-like UA for the NetEase fallback. NetEase's nginx edge answers requests from outside China
    /// with an encrypted hex blob to obvious bot agents; a regular browser UA gets plain JSON.
    /// </summary>
    private const string NetEaseUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        // LRC payloads are full of brackets/quotes; allow the relaxed encoder so non-ASCII (Turkish) lyrics are
        // serialized verbatim into the on-disk cache instead of as \uXXXX escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Shared, connection-pooled client throttled by the max concurrent favourites we care about.</summary>
    private static readonly HttpClient Http = CreateHttpClient(BaseUrl);

    /// <summary>Fallback client for NetEase Cloud Music synced LRC lookup.</summary>
    private static readonly HttpClient NetEaseHttp = CreateNetEaseHttpClient();

    /// <summary>Upper bound on cached in-memory results so long sessions cannot grow without limit.</summary>
    private const int MaxMemoryEntries = 200;

    /// <summary>Drives the &lt;1ms repeat-song path (memory hit or disk hit); bounded to <see cref="MaxMemoryEntries"/>.</summary>
    private readonly ConcurrentDictionary<string, LyricsResult> _memory = new(StringComparer.Ordinal);

    /// <summary>
    /// Tracks in-flight network fetches so concurrent callers for the same track await the existing
    /// fetch instead of stacking up duplicate requests (or returning an empty result).
    /// </summary>
    private readonly ConcurrentDictionary<string, Task<LyricsResult>> _inFlight = new(StringComparer.Ordinal);
    private readonly string _cacheDir;
    private readonly bool _writeDiskCache;

    public LyricsService() : this(null, true)
    {
    }

    /// <param name="cacheDirectory">Override for tests; defaults to %LocalAppData%\SpotifyDynamicIsland\lyrics_cache.</param>
    /// <param name="writeDiskCache">Set to false to keep results in memory only (useful for unit tests).</param>
    internal LyricsService(string? cacheDirectory, bool writeDiskCache)
    {
        _cacheDir = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SpotifyDynamicIsland", "lyrics_cache")
            : cacheDirectory;
        _writeDiskCache = writeDiskCache;
    }

    private static HttpClient CreateHttpClient(string baseUrl, string? referer = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 4,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
        };

        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl, UriKind.Absolute),
            Timeout = RequestTimeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(referer))
        {
            client.DefaultRequestHeaders.Referrer = new Uri(referer, UriKind.Absolute);
        }

        return client;
    }

    private static HttpClient CreateNetEaseHttpClient()
    {
        // Same hardened handler as the LRCLIB client: fixed host, no auto-redirects, pooled connections.
        var client = CreateHttpClient(NetEaseBaseUrl, referer: NetEaseBaseUrl);

        // A regular browser UA (instead of "SpotifyDynamicIsland/1.1.8") is required: from outside China the
        // NetEase edge answers bot-like agents with an encrypted hex blob instead of JSON.
        client.DefaultRequestHeaders.Remove("User-Agent");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", NetEaseUserAgent);
        client.DefaultRequestHeaders.Remove("Accept");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        // Web-player context cookie; keeps search/lyric on the plain-JSON code path abroad.
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");
        return client;
    }

    /// <summary>
    /// Looks up synced lyrics for the given track. Never throws for network/API failures:
    /// failures simply resolve to an empty <see cref="LyricsResult"/> (cached in memory only
    /// so a bad connection isn't hammered, but nothing permanent is persisted to disk).
    /// When <paramref name="useNetEaseFallback"/> is false, the NetEase Cloud Music fallback
    /// is skipped entirely (LRCLIB only).
    /// </summary>
    public async Task<LyricsResult> GetLyricsAsync(string artist, string title, string album, TimeSpan duration, CancellationToken ct = default, bool useNetEaseFallback = true)
    {
        var cleanArtist = Normalize(artist);
        var cleanTitle = Normalize(title);
        var cleanAlbum = Normalize(album);

        if (cleanTitle.Length == 0)
        {
            return EmptyResult;
        }

        var durationSeconds = Math.Max(0, (int)Math.Round(duration.TotalSeconds));
        var trackKey = BuildTrackKey(cleanArtist, cleanTitle, cleanAlbum, durationSeconds);

        // Level 1: in-memory (includes negative/empty results, so we never spam LRCLIB).
        if (_memory.TryGetValue(trackKey, out var inMemory))
        {
            return inMemory.HasSyncedLyrics ? AsCacheHit(inMemory) : inMemory;
        }

        // Level 2: disk cache (only positive results are ever persisted; negatives never touch the disk).
        var disk = TryReadDiskCache(trackKey);
        if (disk is not null)
        {
            // A concurrent caller may have finished the network fetch while we were reading the file;
            // surface that newest result instead of the (slower) disk copy.
            var winner = _memory.GetOrAdd(trackKey, disk);
            return winner.HasSyncedLyrics ? AsCacheHit(winner) : winner;
        }

        // Join an existing network fetch for the same track instead of starting a duplicate one.
        if (_inFlight.TryGetValue(trackKey, out var existingRequest))
        {
            return AsCacheHit(await existingRequest.WaitAsync(ct).ConfigureAwait(false));
        }

        if (_inFlight.Count >= MaxMemoryEntries)
        {
            // Too many tracks are already fetching at once; don't pile on more network work.
            return EmptyResult;
        }

        // The shared fetch runs detached from any single caller's cancellation token so that one
        // caller navigating away cannot cancel the fetch that other callers are awaiting.
        // Cancellation of each individual caller is honored by WaitAsync(ct) below.
        var request = FetchAndCacheAsync(trackKey, cleanArtist, cleanTitle, cleanAlbum, durationSeconds, useNetEaseFallback);
        var inFlight = _inFlight.GetOrAdd(trackKey, request);
        if (ReferenceEquals(inFlight, request))
        {
            _ = request.ContinueWith(
                static (completed, state) =>
                {
                    if (state is { } pair)
                    {
                        var (service, key) = ((LyricsService Service, string Key))pair;
                        service._inFlight.TryRemove(key, out Task<LyricsResult>? _);
                    }
                },
                (ValueTuple<LyricsService, string>?)(this, trackKey),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return AsCacheHit(await inFlight.WaitAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Performs the network fetch for <paramref name="trackKey"/> and populates the caches.
    /// Shared by every concurrent caller asking for the same track.
    /// </summary>
    private async Task<LyricsResult> FetchAndCacheAsync(string trackKey, string artist, string title, string album, int durationSeconds, bool useNetEaseFallback)
    {
        // Never throw out of the shared task: a faulted shared task would surface an unobserved
        // exception (or fault every joined caller) for what is only a lyrics lookup failure.
        LyricsResult result;
        try
        {
            result = await FetchAsync(artist, title, album, durationSeconds, CancellationToken.None, useNetEaseFallback).ConfigureAwait(false);
        }
        catch
        {
            Log.Warn($"Lyrics lookup failed: {artist} - {title}");
            return EmptyResult;
        }

        StoreInMemory(trackKey, result);

        if (result.HasSyncedLyrics && _writeDiskCache)
        {
            WriteDiskCache(trackKey, result);
        }

        return result;
    }

    /// <summary>Stores a result in memory, evicting entries once the <see cref="MaxMemoryEntries"/> cap is reached.</summary>
    private void StoreInMemory(string trackKey, LyricsResult result)
    {
        if (_memory.Count >= MaxMemoryEntries && !_memory.ContainsKey(trackKey))
        {
            // Simple bounded cache: evict the oldest entries (ConcurrentDictionary enumeration is
            // roughly insertion-ordered) until there is room for the new result.
            foreach (var key in _memory.Keys)
            {
                if (_memory.Count < MaxMemoryEntries)
                {
                    break;
                }

                _memory.TryRemove(key, out _);
            }
        }

        _memory[trackKey] = result;
    }

    private static async Task<LyricsResult> FetchAsync(string artist, string title, string album, int durationSeconds, CancellationToken ct, bool useNetEaseFallback)
    {
        // 1) Exact match endpoint.
        var exact = await TryGetAsync(BuildGetUrl(artist, title, album, durationSeconds), ct).ConfigureAwait(false);
        if (exact is not null)
        {
            var lines = ParseLrc(exact.SyncedLyrics);
            if (lines.Count > 0)
            {
                return new LyricsResult { Lines = lines, PlainLyrics = exact.PlainLyrics };
            }
        }

        // 2) Relaxed match endpoint.
        var relaxed = await TrySearchAsync(artist, title, durationSeconds, ct).ConfigureAwait(false);
        if (relaxed is not null)
        {
            var lines = ParseLrc(relaxed.SyncedLyrics);
            if (lines.Count > 0)
            {
                return new LyricsResult { Lines = lines, PlainLyrics = relaxed.PlainLyrics };
            }
        }

        // 3) Retry with slightly cleaned up title/artist (strip " - Remastered...", "(feat. ...)", etc.).
        var strippedTitle = StripTitleNoise(title);
        var strippedArtist = StripArtistNoise(artist);
        var changed = !string.Equals(strippedTitle, title, StringComparison.Ordinal)
                      || !string.Equals(strippedArtist, artist, StringComparison.Ordinal);

        if (changed && strippedTitle.Length > 0)
        {
            var retry = await TryGetAsync(BuildGetUrl(strippedArtist, strippedTitle, CleanAlbum(album), durationSeconds), ct).ConfigureAwait(false);
            if (retry is not null)
            {
                var lines = ParseLrc(retry.SyncedLyrics);
                if (lines.Count > 0)
                {
                    return new LyricsResult { Lines = lines, PlainLyrics = retry.PlainLyrics };
                }
            }

            var retrySearch = await TrySearchAsync(strippedArtist, strippedTitle, durationSeconds, ct).ConfigureAwait(false);
            if (retrySearch is not null)
            {
                var lines = ParseLrc(retrySearch.SyncedLyrics);
                if (lines.Count > 0)
                {
                    return new LyricsResult { Lines = lines, PlainLyrics = retrySearch.PlainLyrics };
                }
            }
        }

        // 4) Free-text LRCLIB query fallback (more forgiving of diacritics/Turkish characters & artist formatting).
        //    Only time-synced hits are useful here: the UI renders synced lyrics exclusively, so plain-only
        //    hits are ignored and the NetEase synced fallback gets a chance instead.
        var searchTitle = strippedTitle.Length > 0 ? strippedTitle : title;
        var searchArtist = strippedArtist.Length > 0 ? strippedArtist : artist;
        var freeQuery = searchArtist.Length > 0 ? $"{searchArtist} {searchTitle}" : searchTitle;

        var queryMatch = await TryQuerySearchAsync(freeQuery, searchArtist, searchTitle, durationSeconds, ct).ConfigureAwait(false);
        if (queryMatch is not null)
        {
            var lines = ParseLrc(queryMatch.SyncedLyrics);
            if (lines.Count > 0)
            {
                return new LyricsResult { Lines = lines, PlainLyrics = queryMatch.PlainLyrics };
            }
        }

        // 5) NetEase Cloud Music fallback (free, no API key, broad global + Turkish synced LRC catalog).
        //    Uses the plain-JSON /api/cloudsearch/pc + /api/song/lyric endpoints; /api/search/get/web is not
        //    usable from outside China (it returns an encrypted hex string in "result").
        //    Skipped entirely when UseNetEaseFallback is false (LRCLIB only).
        if (useNetEaseFallback)
        {
            var netEaseResult = await TryFetchNetEaseAsync(searchArtist, searchTitle, durationSeconds, ct).ConfigureAwait(false);
            if (netEaseResult is not null && netEaseResult.HasSyncedLyrics)
            {
                return netEaseResult;
            }
        }

        Log.Warn($"Lyrics not found: {searchArtist} - {searchTitle}");
        return EmptyResult;
    }

    private static string BuildGetUrl(string artist, string title, string album, int durationSeconds)
    {
        var sb = new StringBuilder("get?");
        sb.Append("artist_name=").Append(Uri.EscapeDataString(artist));
        sb.Append("&track_name=").Append(Uri.EscapeDataString(title));
        if (album.Length > 0)
        {
            sb.Append("&album_name=").Append(Uri.EscapeDataString(album));
        }

        sb.Append("&duration=").Append(durationSeconds.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string BuildSearchUrl(string artist, string title)
    {
        var sb = new StringBuilder("search?");
        if (title.Length > 0)
        {
            sb.Append("track_name=").Append(Uri.EscapeDataString(title));
        }

        if (artist.Length > 0)
        {
            if (sb.Length > "search?".Length)
            {
                sb.Append('&');
            }

            sb.Append("artist_name=").Append(Uri.EscapeDataString(artist));
        }

        return sb.ToString();
    }

    private static async Task<LrcItem?> TryGetAsync(string relativeUrl, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(relativeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await ReadItemAsync(response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Log.Warn("LRCLIB lookup failed");
            return null;
        }
    }

    private static async Task<LrcItem?> TrySearchAsync(string artist, string title, int durationSeconds, CancellationToken ct)
    {
        if (title.Length == 0 && artist.Length == 0)
        {
            return null;
        }

        try
        {
            using var response = await Http.GetAsync(BuildSearchUrl(artist, title), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var candidates = await DeserializeBoundedAsync<List<LrcItem>>(response, ct).ConfigureAwait(false);
            if (candidates is null || candidates.Count == 0)
            {
                return null;
            }

            LrcItem? best = null;
            var bestScore = double.MaxValue;

            foreach (var candidate in candidates)
            {
                if (candidate is null || string.IsNullOrWhiteSpace(candidate.SyncedLyrics))
                {
                    continue;
                }

                // When duration is unknown (e.g. TV/movie apps like Disney+ reporting 0:00),
                // require an actual title match so unrelated songs cannot slip through.
                if (durationSeconds <= 0 && title.Length > 0 && !IsSameText(Normalize(candidate.TrackName), title))
                {
                    continue;
                }

                var score = ScoreCandidate(candidate, artist, title, durationSeconds);
                if (best is null || score < bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Log.Warn("LRCLIB search failed");
            return null;
        }
    }

    private static async Task<LrcItem?> TryQuerySearchAsync(string query, string artist, string title, int durationSeconds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        // Without both artist and duration (typical of TV/video players like Disney+),
        // free-text search can only produce random false positives.
        if (durationSeconds <= 0 && string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        try
        {
            var url = "search?q=" + Uri.EscapeDataString(query);
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var candidates = await DeserializeBoundedAsync<List<LrcItem>>(response, ct).ConfigureAwait(false);
            if (candidates is null || candidates.Count == 0)
            {
                return null;
            }

            LrcItem? best = null;
            var bestScore = double.MaxValue;

            foreach (var candidate in candidates)
            {
                if (candidate is null || string.IsNullOrWhiteSpace(candidate.SyncedLyrics))
                {
                    continue;
                }

                // Guard against unrelated songs when using free-text search: require reasonable duration match if known.
                if (durationSeconds > 0 && candidate.Duration is > 0 && Math.Abs(candidate.Duration.Value - durationSeconds) > 12)
                {
                    continue;
                }

                if (title.Length > 0 && !IsSameText(Normalize(candidate.TrackName), title))
                {
                    continue;
                }

                var score = ScoreCandidate(candidate, artist, title, durationSeconds);
                if (best is null || score < bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Log.Warn("LRCLIB free-text search failed");
            return null;
        }
    }

    private static async Task<LyricsResult?> TryFetchNetEaseAsync(string artist, string title, int durationSeconds, CancellationToken ct)
    {
        var query = artist.Length > 0 ? $"{artist} {title}" : title;
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        // Without both artist and duration (e.g. Disney+/video sessions), avoid returning random soundtrack tracks.
        if (durationSeconds <= 0 && string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        try
        {
            // Plain-JSON web search. (/api/search/get/web returns an encrypted hex blob from outside China and
            // cannot be deserialized; /api/cloudsearch/pc answers plain JSON everywhere with the same catalog.)
            var songs = await SearchNetEaseAsync(query, artist, title, ct).ConfigureAwait(false);
            if (songs is null || songs.Count == 0)
            {
                return null;
            }

            // Rank candidates by duration proximity + title/artist similarity.
            var ranked = new List<(NetEaseSong Song, double Score)>(songs.Count);
            foreach (var song in songs)
            {
                if (song is null || song.Id <= 0)
                {
                    continue;
                }

                var songDurationSec = song.DurationMs > 0 ? song.DurationMs / 1000.0 : 0;
                if (durationSeconds > 0 && songDurationSec > 0 && Math.Abs(songDurationSec - durationSeconds) > 12)
                {
                    continue;
                }

                var score = songDurationSec > 0 && durationSeconds > 0
                    ? Math.Abs(songDurationSec - durationSeconds)
                    : 60;

                var songTitle = Normalize(song.Name);
                if (title.Length > 0 && !IsSameText(songTitle, title))
                {
                    continue;
                }

                var artistMatched = false;
                if (artist.Length > 0 && song.Artists is not null)
                {
                    foreach (var a in song.Artists)
                    {
                        var aName = Normalize(a?.Name);
                        if (aName.Length > 0 && (aName.Contains(artist, StringComparison.OrdinalIgnoreCase)
                            || artist.Contains(aName, StringComparison.OrdinalIgnoreCase)))
                        {
                            artistMatched = true;
                            break;
                        }
                    }

                    if (!artistMatched)
                    {
                        score += 2;
                    }
                }

                ranked.Add((song, score));
            }

            if (ranked.Count == 0)
            {
                return null;
            }

            ranked.Sort((a, b) => a.Score.CompareTo(b.Score));

            // Try the best few matches in case a candidate has no synced LRC (NetEase often lists several
            // song ids for the same track, some without lyrics).
            var attempts = Math.Min(3, ranked.Count);
            for (var i = 0; i < attempts; i++)
            {
                var songId = ranked[i].Song.Id;
                var lyricUrl = $"api/song/lyric?id={songId.ToString(CultureInfo.InvariantCulture)}&lv=1&kv=1&tv=-1&os=pc";
                using var lyricResponse = await NetEaseHttp.GetAsync(lyricUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!lyricResponse.IsSuccessStatusCode)
                {
                    continue;
                }

                var lyricPayload = await DeserializeBoundedAsync<NetEaseLyricResponse>(lyricResponse, ct).ConfigureAwait(false);
                var rawLrc = lyricPayload?.Lrc?.Lyric;
                if (string.IsNullOrWhiteSpace(rawLrc))
                {
                    continue;
                }

                var lines = ParseLrc(rawLrc);
                if (lines.Count > 0)
                {
                    return new LyricsResult { Lines = lines };
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Log.Warn("NetEase lyrics fallback failed");
            return null;
        }
    }

    /// <summary>
    /// Queries NetEase's plain-JSON search (<c>api/cloudsearch/pc</c>). The primary attempt sends the full query;
    /// when nothing plausible comes back and diacritics are involved, a diacritic-stripped query is tried too
    /// (the NetEase index matches "Simarik" where "Şımarık" can miss). Returns the raw song list (possibly empty).
    /// </summary>
    private static async Task<List<NetEaseSong>?> SearchNetEaseAsync(string query, string artist, string title, CancellationToken ct)
    {
        var songs = await SearchNetEaseCoreAsync(query, ct).ConfigureAwait(false);
        if (HasPlausibleMatch(songs, artist, title))
        {
            return songs;
        }

        var foldedQuery = Fold(query);
        if (foldedQuery.Length > 0 && !string.Equals(foldedQuery, query, StringComparison.Ordinal))
        {
            var folded = await SearchNetEaseCoreAsync(foldedQuery, ct).ConfigureAwait(false);
            if (folded is not null && folded.Count > 0)
            {
                return folded;
            }
        }

        return songs;
    }

    private static async Task<List<NetEaseSong>?> SearchNetEaseCoreAsync(string query, CancellationToken ct)
    {
        var searchUrl = "api/cloudsearch/pc?s=" + Uri.EscapeDataString(query) + "&type=1&limit=8&offset=0";
        using var searchResponse = await NetEaseHttp.GetAsync(searchUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!searchResponse.IsSuccessStatusCode)
        {
            return null;
        }

        var searchPayload = await DeserializeBoundedAsync<NetEaseSearchPayload>(searchResponse, ct).ConfigureAwait(false);
        return searchPayload?.Result?.Songs;
    }

    private static bool HasPlausibleMatch(List<NetEaseSong>? songs, string artist, string title)
    {
        if (songs is null || songs.Count == 0)
        {
            return false;
        }

        if (title.Length == 0)
        {
            return true;
        }

        foreach (var song in songs)
        {
            if (song is null)
            {
                continue;
            }

            if (IsSameText(Normalize(song.Name), title))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Case/punctuation-insensitive title comparison that also tolerates diacritic differences.</summary>
    private static bool IsSameText(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(Fold(a), Fold(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Case-fold and strip diacritics/marks ("Şımarık" → "simarik", "Öp" → "op"; also folds 'ı' → "i").</summary>
    private static string Fold(string? value)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(normalized.Length);
        foreach (var rune in normalized.EnumerateRunes())
        {
            // Invariant normalization does not decompose these into base + combining mark.
            if (rune.Value == 'ı')
            {
                sb.Append('i');
                continue;
            }

            if (rune.Value == 'İ')
            {
                sb.Append('I');
                continue;
            }

            var formD = rune.ToString().Normalize(NormalizationForm.FormD);
            foreach (var inner in formD.EnumerateRunes())
            {
                if (Rune.GetUnicodeCategory(inner) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(inner.ToString());
                }
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Lower is better: duration proximity dominates, text similarity breaks ties.</summary>
    private static double ScoreCandidate(LrcItem candidate, string artist, string title, int durationSeconds)
    {
        // Duration proximity is the primary signal: a real match is almost always within a couple of seconds.
        var score = candidate.Duration is > 0 && durationSeconds > 0
            ? Math.Abs(candidate.Duration.Value - durationSeconds)
            : 60;

        // Text similarity only nudges the choice (weights are in "seconds" so they can't override a clear duration gap).
        if (title.Length > 0 && !string.Equals(Normalize(candidate.TrackName), title, StringComparison.OrdinalIgnoreCase))
        {
            score += 3;
        }

        if (artist.Length > 0 && !Normalize(candidate.ArtistName).Contains(artist, StringComparison.OrdinalIgnoreCase))
        {
            score += 2;
        }

        return score;
    }

    private const int MaxHttpResponseBytes = 2 * 1024 * 1024; // 2 MB cap against oversized payloads

    private static async Task<LrcItem?> ReadItemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        return await DeserializeBoundedAsync<LrcItem>(response, ct).ConfigureAwait(false);
    }

    private static async Task<T?> DeserializeBoundedAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is > MaxHttpResponseBytes)
        {
            return default;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxHttpResponseBytes)
            {
                return default;
            }
            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(buffer, JsonOptions, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses LRC content into chronologically sorted lines. Supports [mm:ss], [mm:ss.xx], [mm:ss.xxx],
    /// multiple timestamps per line (e.g. [00:12.00][01:15.50]Chorus), ignores metadata tags such as
    /// [ar:...], [ti:...], [offset:...] and trims empty/whitespace-only lyric lines.
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseLrc(string? lrcContent)
    {
        if (string.IsNullOrWhiteSpace(lrcContent))
        {
            return Array.Empty<LyricLine>();
        }

        // Tolerate a UTF-8 BOM at the start of the payload; otherwise the first "[" would be missed.
        var content = lrcContent[0] == '\uFEFF' ? lrcContent.Substring(1) : lrcContent;

        var parsed = new List<LyricLine>();
        var lines = content.Split('\n');

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // Collect all leading timestamp tags on this line; anything after them is the lyric text.
            // Lines must start with a timestamp tag, so metadata such as [ar:...], [ti:...], [offset:...]
            // and plain-text lines are skipped with a single cheap check.
            if (line[0] != '[')
            {
                continue;
            }

            var timestamps = new List<TimeSpan>();
            var index = 0;

            while (index < line.Length && line[index] == '[')
            {
                var close = line.IndexOf(']', index + 1);
                if (close < 0)
                {
                    break;
                }

                if (!TryParseTimestamp(line.Substring(index + 1, close - index - 1), out var timestamp))
                {
                    // Hit a non-timestamp bracket (e.g. "[ar:" metadata or "[brackets]" inside lyric text): stop here.
                    break;
                }

                timestamps.Add(timestamp);
                index = close + 1;
            }

            if (timestamps.Count == 0)
            {
                continue;
            }

            // Anything after the last timestamp tag is the lyric text (kept verbatim, just trimmed).
            var text = line.Substring(index).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            foreach (var timestamp in timestamps)
            {
                parsed.Add(new LyricLine(timestamp, text));
            }
        }

        if (parsed.Count == 0)
        {
            return Array.Empty<LyricLine>();
        }

        parsed.Sort(static (a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return StripLeadingCredits(StripSyncCredits(parsed).ToList());
    }

    /// <summary>
    /// Removes leading NetEase-style CJK credit metadata lines (e.g. "作曲 : ...", "作词 : ...", "编曲 : ...")
    /// at the very beginning of a track. Stops at the first non-credit line so real lyrics later in the song
    /// are never touched.
    /// </summary>
    private static IReadOnlyList<LyricLine> StripLeadingCredits(List<LyricLine> lines)
    {
        var firstLyricIndex = 0;
        while (firstLyricIndex < lines.Count && LeadingCreditRegex.IsMatch(lines[firstLyricIndex].Text))
        {
            firstLyricIndex++;
        }

        if (firstLyricIndex == 0 || firstLyricIndex >= lines.Count)
        {
            return lines;
        }

        return lines.GetRange(firstLyricIndex, lines.Count - firstLyricIndex);
    }

    /// <summary>
    /// Removes sync/lyric-credit lines (e.g. "Synced by user", multilingual equivalents) from
    /// <i>anywhere</i> in the song — not just the start or end. Lines that merely contain these
    /// words as part of a longer sentence are preserved because the regex is anchored to the full line.
    /// </summary>
    private static IReadOnlyList<LyricLine> StripSyncCredits(List<LyricLine> lines)
    {
        if (lines.Count == 0)
        {
            return lines;
        }

        var kept = new List<LyricLine>(lines.Count);
        foreach (var line in lines)
        {
            if (!SyncCreditRegex.IsMatch(line.Text))
            {
                kept.Add(line);
            }
        }

        return kept.Count == lines.Count ? lines : kept;
    }

    /// <summary>
    /// Binary search for the latest line whose timestamp is at or before <paramref name="position"/> + offset.
    /// Returns -1 before the first line.
    /// </summary>
    public static int FindActiveLineIndex(IReadOnlyList<LyricLine> lines, TimeSpan position, int offsetMs = 0)
    {
        if (lines is null || lines.Count == 0)
        {
            return -1;
        }

        var target = position + TimeSpan.FromMilliseconds(offsetMs);
        var low = 0;
        var high = lines.Count - 1;
        var result = -1;

        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            if (lines[mid].Timestamp <= target)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    internal static bool TryParseTimestamp(string tag, out TimeSpan timestamp)
    {
        timestamp = TimeSpan.Zero;
        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        // Reject metadata tags like ar, ti, al, by, offset, length, re, ve.
        // Time format: mm:ss, mm:ss.x, mm:ss.xx, mm:ss.xxx, or with a colon as the fraction separator.
        var colon = tag.IndexOf(':');
        if (colon <= 0 || colon == tag.Length - 1)
        {
            return false;
        }

        var minutesSpan = tag.AsSpan(0, colon);
        var rest = tag.AsSpan(colon + 1);

        var secondSep = -1;
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            if (c == '.' || c == ':')
            {
                secondSep = i;
                break;
            }
        }

        var secondsSpan = secondSep >= 0 ? rest.Slice(0, secondSep) : rest;
        var fractionSpan = secondSep >= 0 ? rest.Slice(secondSep + 1) : ReadOnlySpan<char>.Empty;

        if (!IsDigits(minutesSpan) || !IsDigits(secondsSpan))
        {
            return false;
        }

        if (fractionSpan.Length > 0 && (!IsDigits(fractionSpan) || fractionSpan.Length > 3))
        {
            return false;
        }

        if (!int.TryParse(minutesSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            !int.TryParse(secondsSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var milliseconds = 0;
        if (fractionSpan.Length > 0)
        {
            if (!int.TryParse(fractionSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var fraction))
            {
                return false;
            }

            milliseconds = fractionSpan.Length switch
            {
                1 => fraction * 100,
                2 => fraction * 10,
                _ => fraction,
            };
        }

        timestamp = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(milliseconds);
        return true;
    }

    private static bool IsDigits(ReadOnlySpan<char> span)
    {
        if (span.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] < '0' || span[i] > '9')
            {
                return false;
            }
        }

        return true;
    }

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var collapsed = WhitespaceRegex.Replace(value, " ");
        return collapsed.Trim();
    }

    private static string CleanAlbum(string album) => StripTitleNoise(album);

    /// <summary>Removes common suffix decorations that break exact LRCLIB matches.</summary>
    internal static string StripTitleNoise(string title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return string.Empty;
        }

        var value = title;

        // " - Remastered 2011", " - 2015 Remaster", " - Radio Edit", " - Acoustic", etc.
        value = DashSuffixRegex.Replace(value, string.Empty);

        // Parenthesised decorations: (feat. ...), (ft. ...), (with ...), (Remastered...), (Live...), (Official Video), etc.
        value = ParenthesizedNoiseRegex.Replace(value, string.Empty);

        // Trailing "[Remastered]" style suffixes.
        value = BracketNoiseRegex.Replace(value, string.Empty);

        return Normalize(value);
    }

    /// <summary>Removes featured-artist decorations from the artist field.</summary>
    internal static string StripArtistNoise(string artist)
    {
        if (string.IsNullOrEmpty(artist))
        {
            return string.Empty;
        }

        var value = FeatureSplitRegex.Replace(artist, string.Empty);
        value = ParenthesizedNoiseRegex.Replace(value, string.Empty);
        return Normalize(value);
    }

    private static string BuildTrackKey(string artist, string title, string album, int durationSeconds)
    {
        var normalizedTitle = title.ToUpperInvariant();
        var normalizedArtist = artist.ToUpperInvariant();
        var normalizedAlbum = album.ToUpperInvariant();
        var raw = string.Concat(normalizedArtist, "\u001F", normalizedTitle, "\u001F", normalizedAlbum, "\u001F", durationSeconds.ToString(CultureInfo.InvariantCulture));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private string GetCachePath(string trackKey) => Path.Combine(_cacheDir, trackKey + ".json");

    private LyricsResult? TryReadDiskCache(string trackKey)
    {
        if (!_writeDiskCache)
        {
            return null;
        }

        try
        {
            var path = GetCachePath(trackKey);
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            var envelope = JsonSerializer.Deserialize<CacheEnvelope>(json, JsonOptions);
            if (envelope?.Lines is null || envelope.Lines.Count == 0)
            {
                return null;
            }

            var lines = new List<LyricLine>(envelope.Lines.Count);
            foreach (var item in envelope.Lines)
            {
                if (item is null || string.IsNullOrEmpty(item.Text))
                {
                    continue;
                }

                lines.Add(new LyricLine(TimeSpan.FromMilliseconds(item.TimeMs), item.Text));
            }

            if (lines.Count == 0)
            {
                return null;
            }

            return new LyricsResult
            {
                Lines = StripLeadingCredits(StripSyncCredits(lines).ToList()),
                PlainLyrics = envelope.PlainLyrics,
                FromCache = true,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Creates a shallow copy of a cached positive result flagged as served from cache.</summary>
    private static LyricsResult AsCacheHit(LyricsResult cached) => new()
    {
        Lines = cached.Lines,
        PlainLyrics = cached.PlainLyrics,
        FromCache = true,
    };

    private void WriteDiskCache(string trackKey, LyricsResult result)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var path = GetCachePath(trackKey);

            var envelope = new CacheEnvelope
            {
                PlainLyrics = result.PlainLyrics,
                Lines = new List<CachedLine>(result.Lines.Count),
            };

            foreach (var line in result.Lines)
            {
                envelope.Lines.Add(new CachedLine
                {
                    TimeMs = (long)line.Timestamp.TotalMilliseconds,
                    Text = line.Text,
                });
            }

            // Write atomically so a crash mid-write never leaves a corrupt cache entry behind.
            var tempPath = path + ".tmp";
            var json = JsonSerializer.Serialize(envelope, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
#if NET5_0_OR_GREATER
            File.Move(tempPath, path, overwrite: true);
#else
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            File.Move(tempPath, path);
#endif
        }
        catch
        {
            // Cache writes are best-effort only.
        }
    }

    private static readonly LyricsResult EmptyResult = new();

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex DashSuffixRegex = new(
        @"\s+-\s+(?:remaster(?:ed)?(?:\s*\d{4})?|radio\s+edit|album\s+version|single\s+version|acoustic.*|live.*|instrumental.*|explicit.*|mono|stereo|deluxe.*|bonus.*|extended.*|\d{4}\s+remaster.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex ParenthesizedNoiseRegex = new(
        @"\s*[\(\[](?:feat\.?|ft\.?|featuring|with\s|remaster(?:ed)?|live|official(?:\s+(?:video|audio|music\s+video))?|lyric\s+video|audio|explicit|clean|radio\s+edit|acoustic|instrumental|demo|mono|stereo|bonus\s+track|deluxe|from\s+.*)[^\)\]]*[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex BracketNoiseRegex = new(
        @"\s*\[[^\]]*(?:remaster|live|official|audio|video|acoustic|instrumental)[^\]]*\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex FeatureSplitRegex = new(
        @"\s*(?:,|&|/|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\sx\s).*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex LeadingCreditRegex = new(
        @"^(?:作[词詞]人?|作曲人?|[编編]曲人?|制[作]人|製作人|混音[师師]?|母[带帶][师師]?|[录錄]音[室师師]?|和[声聲]|[监監]制|出品|发[行]|發行|[统統][筹籌]|文案|封面|演唱|原唱|翻唱|吉他|[贝貝]斯|鼓|[键鍵][盘盤]|弦[乐樂]|[后後]期|[词詞曲编編])\s*[:：]",
        RegexOptions.Compiled, RegexTimeout);

    /// <summary>
    /// Matches a line that consists <i>solely</i> of a sync/lyrics credit (e.g. "Synced by user",
    /// "LRC by user", "Senkronize eden kullanici", "Sincronizado por usuario", ...). It is anchored
    /// to the whole line so ordinary lyric sentences that merely contain these words are kept. After
    /// the credit phrase, an optional short handle of up to 3 whitespace-separated tokens is allowed
    /// (a real credit handle); longer sentence continuations fall through and are not stripped.
    /// </summary>
    private static readonly Regex SyncCreditRegex = new(
        @"^\s*(?:" +
        @"sync(?:ed)?\s+by|" +
        @"synchronized\s+by|" +
        @"lrc\s+by|" +
        @"senkronize\s+eden|" +
        @"senkronizasyon|" +
        @"sincronizado\s+por|" +
        @"sincronizada\s+por|" +
        @"synchronis[ée]e?\s+par|" +
        @"synchronisiert\s+von|" +
        @"sincronizzato\s+da|" +
        @"синхронизировано(?:\s+от)?" +
        @")" +
        @"(?:\s*[:：\-])?(?:\s+\S+){0,3}\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private sealed class LrcItem
    {
        [JsonPropertyName("trackName")]
        public string? TrackName { get; set; }

        [JsonPropertyName("artistName")]
        public string? ArtistName { get; set; }

        [JsonPropertyName("albumName")]
        public string? AlbumName { get; set; }

        [JsonPropertyName("duration")]
        public double? Duration { get; set; }

        [JsonPropertyName("syncedLyrics")]
        public string? SyncedLyrics { get; set; }

        [JsonPropertyName("plainLyrics")]
        public string? PlainLyrics { get; set; }
    }

    private sealed class CacheEnvelope
    {
        // Unknown JSON properties (e.g. a legacy "artist"/"title" written by older versions) are ignored
        // by System.Text.Json by default, so existing on-disk cache entries stay readable.
        [JsonPropertyName("plainLyrics")]
        public string? PlainLyrics { get; set; }

        [JsonPropertyName("lines")]
        public List<CachedLine>? Lines { get; set; }
    }

    private sealed class CachedLine
    {
        [JsonPropertyName("t")]
        public long TimeMs { get; set; }

        [JsonPropertyName("x")]
        public string? Text { get; set; }
    }

    private sealed class NetEaseSearchPayload
    {
        [JsonPropertyName("result")]
        public NetEaseSearchResult? Result { get; set; }
    }

    private sealed class NetEaseSearchResult
    {
        [JsonPropertyName("songs")]
        public List<NetEaseSong>? Songs { get; set; }
    }

    private sealed class NetEaseSong
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Song length in milliseconds (cloudsearch/pc calls it "dt"; legacy endpoints used "duration").</summary>
        [JsonPropertyName("dt")]
        public long DurationMs { get; set; }

        [JsonPropertyName("ar")]
        public List<NetEaseArtist>? Artists { get; set; }
    }

    private sealed class NetEaseArtist
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class NetEaseLyricResponse
    {
        [JsonPropertyName("lrc")]
        public NetEaseLrcBlock? Lrc { get; set; }
    }

    private sealed class NetEaseLrcBlock
    {
        [JsonPropertyName("lyric")]
        public string? Lyric { get; set; }
    }
}
