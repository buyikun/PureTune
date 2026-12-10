using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed record CatalogProbeResult(string SourceId, bool Success, int ResultCount, string? Error);

public sealed class GDStudioMusicService
{
    private const string ApiBase = "https://music-api.gdstudio.xyz/api.php";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, List<TrackItem> Tracks)> SearchCache = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SearchGates = new();
    private static readonly string[] SourcesInternal = ["wy", "kw", "tx", "kg", "mg"];
    private static readonly IReadOnlyDictionary<string, (string ApiSource, string Id)> SourceAliases =
        new Dictionary<string, (string ApiSource, string Id)>(StringComparer.OrdinalIgnoreCase)
        {
            ["netease"] = ("netease", "wy"), ["wy"] = ("netease", "wy"),
            ["kuwo"] = ("kuwo", "kw"), ["kw"] = ("kuwo", "kw"),
            ["tencent"] = ("tencent", "tx"), ["qq"] = ("tencent", "tx"), ["tx"] = ("tencent", "tx"),
            ["kugou"] = ("kugou", "kg"), ["kg"] = ("kugou", "kg"),
            ["migu"] = ("migu", "mg"), ["mg"] = ("migu", "mg")
        };

    public static IReadOnlyList<string> Sources => SourcesInternal;

    public static string SourceDisplayName(string source) => source switch
    {
        "wy" => "网易云", "kw" => "酷我", "tx" => "QQ 音乐", "kg" => "酷狗", "mg" => "咪咕", _ => source
    };

    public async Task<List<CatalogProbeResult>> ProbeSourcesAsync(CancellationToken ct = default)
    {
        var results = await Task.WhenAll(SourcesInternal.Select(async source =>
        {
            try
            {
                var tracks = await SearchSongsAsync(source, "love", 1, ct);
                return new CatalogProbeResult(source, tracks.Count > 0, tracks.Count, tracks.Count > 0 ? null : "接口返回空结果");
            }
            catch (Exception ex) { return new CatalogProbeResult(source, false, 0, ex.Message); }
        }));
        return results.ToList();
    }

    public async Task<List<TrackItem>> SearchSongsAsync(string source, string keyword, int count = 12, CancellationToken ct = default)
    {
        if (!SourcesInternal.Contains(source, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(keyword)) return [];
        string normalizedKeyword = keyword.Trim();
        string cacheKey = $"{source}:{normalizedKeyword.ToLowerInvariant()}:{count}";
        if (SearchCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Tracks.Select(CloneTrack).ToList();

        var gate = SearchGates.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (SearchCache.TryGetValue(cacheKey, out cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Tracks.Select(CloneTrack).ToList();

            var uri = new Uri($"{ApiBase}?types=search&source={GetApiSource(source)}&name={Uri.EscapeDataString(normalizedKeyword)}&count={Math.Clamp(count, 1, 20)}");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "PureTune-LX-Compatible/1.0");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var tracks = new List<TrackItem>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string id = ReadString(item, "id", "songmid", "hash");
                string name = ReadString(item, "name", "title");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                string providerRaw = ReadString(item, "source");
                string providerSource;
                string actualSource;
                if (!string.IsNullOrWhiteSpace(providerRaw) && SourceAliases.TryGetValue(providerRaw, out var alias))
                {
                    providerSource = alias.ApiSource;
                    actualSource = alias.Id;
                }
                else
                {
                    providerSource = GetApiSource(source);
                    actualSource = source;
                }
                string artists = ReadArtists(item, "artist", "artists", "singer");
                var track = new TrackItem
                {
                    Id = CreateStableTrackId(actualSource, id),
                    NeteaseIdForFavorite = actualSource == "wy" && long.TryParse(id, out long neId)
                        ? neId
                        : long.TryParse(ReadString(item, "netease_id", "song_id"), out neId) ? neId : 0,
                    Source = actualSource == "tx" ? MusicSource.QQ : MusicSource.Netease,
                    LXSourceId = actualSource,
                    LXTrackId = id,
                    GDSourceId = providerSource,
                    ExternalId = id,
                    Name = name,
                    Artists = artists,
                    PrimaryArtistName = SplitArtists(artists).FirstOrDefault() ?? string.Empty,
                    Album = ReadString(item, "album"),
                    CoverUrl = ReadString(item, "pic", "pic_url", "cover", "cover_url"),
                    DurationMs = ReadDurationMs(item),
                    Fee = ReadInt(item, "fee", "vip")
                };
                track.ArtistList = SplitArtists(artists).Select((artist, index) => new ArtistRef
                {
                    Name = artist,
                    Id = index == 0 ? track.PrimaryArtistId : 0,
                    ExternalId = $"lx:{actualSource}:{artist}"
                }).ToList();
                tracks.Add(track);
            }

            SearchCache[cacheKey] = (DateTime.UtcNow.AddMinutes(8), tracks.Select(CloneTrack).ToList());
            if (SearchCache.Count > 400)
                foreach (var pair in SearchCache.Where(pair => pair.Value.ExpiresAt <= DateTime.UtcNow).Take(80)) SearchCache.TryRemove(pair.Key, out _);
            return tracks;
        }
        finally { gate.Release(); }
    }

    public async Task<(string? Url, AudioQuality? ActualQuality)> GetPlayUrlAsync(TrackItem track, AudioQuality quality, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.LXTrackId) || string.IsNullOrWhiteSpace(track.GDSourceId)) return (null, null);
        foreach (var item in QualityChain(quality))
        {
            var uri = new Uri($"{ApiBase}?types=url&source={Uri.EscapeDataString(track.GDSourceId)}&id={Uri.EscapeDataString(track.LXTrackId)}&br={item.Bitrate}");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "PureTune-LX-Compatible/1.0");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) continue;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            string url = ReadString(doc.RootElement, "url");
            if (string.IsNullOrWhiteSpace(url) && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                url = ReadString(data, "url");
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return (url, item.Quality);
        }
        return (null, null);
    }

    private static string GetApiSource(string source) => source switch
    {
        "wy" => "netease", "kw" => "kuwo", "tx" => "tencent", "kg" => "kugou", "mg" => "migu",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static List<(int Bitrate, AudioQuality Quality)> QualityChain(AudioQuality quality) => quality switch
    {
        AudioQuality.Master or AudioQuality.Spatial or AudioQuality.HiRes => [(999, AudioQuality.Master), (740, AudioQuality.Lossless), (320, AudioQuality.ExHigh), (128, AudioQuality.Standard)],
        AudioQuality.Lossless => [(740, AudioQuality.Lossless), (320, AudioQuality.ExHigh), (128, AudioQuality.Standard)],
        AudioQuality.ExHigh or AudioQuality.Higher => [(320, AudioQuality.ExHigh), (128, AudioQuality.Standard)],
        _ => [(128, AudioQuality.Standard)]
    };

    private static long CreateStableTrackId(string source, string id)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in source + ":" + id) { hash ^= c; hash *= 1099511628211UL; }
            return long.MinValue + (long)(hash & 0x3FFFFFFFFFFFFFFFUL);
        }
    }

    private static string ReadString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }
        return string.Empty;
    }

    private static int ReadInt(JsonElement element, params string[] names)
    {
        foreach (var name in names)
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return 0;
    }

    private static string ReadArtists(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
            if (value.ValueKind == JsonValueKind.Array)
                return string.Join(" / ", value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString()).Where(item => !string.IsNullOrWhiteSpace(item)));
        }
        return string.Empty;
    }

    private static IEnumerable<string> SplitArtists(string artists)
        => artists.Split([" / ", "/", "、", ",", "，", "&"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static long ReadDurationMs(JsonElement item)
    {
        foreach (var name in new[] { "duration", "time", "interval", "dt" })
        {
            if (!item.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)) return number > 100_000 ? number : number * 1000;
            if (value.ValueKind == JsonValueKind.String)
            {
                var parts = (value.GetString() ?? string.Empty).Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out int minutes) && int.TryParse(parts[1], out int seconds)) return (minutes * 60L + seconds) * 1000;
            }
        }
        return 0;
    }

    private static TrackItem CloneTrack(TrackItem track) => new()
    {
        Id = track.Id,
        NeteaseIdForFavorite = track.NeteaseIdForFavorite,
        Source = track.Source,
        LXSourceId = track.LXSourceId,
        LXTrackId = track.LXTrackId,
        GDSourceId = track.GDSourceId,
        ExternalId = track.ExternalId,
        Name = track.Name,
        Artists = track.Artists,
        PrimaryArtistName = track.PrimaryArtistName,
        Album = track.Album,
        CoverUrl = track.CoverUrl,
        DurationMs = track.DurationMs,
        Fee = track.Fee,
        ArtistList = track.ArtistList.Select(artist => new ArtistRef { Id = artist.Id, Name = artist.Name, ExternalId = artist.ExternalId }).ToList()
    };
}
