using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>Searches the five native musicSdk catalogs; playback URLs remain the job of user-added LX scripts.</summary>
public sealed class CatalogSearchService(NeteaseApiClient netease, QQMusicApiClient qq)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    public static readonly string[] Sources = ["wy", "tx", "kw", "kg", "mg"];
    public static string DisplayName(string source) => source switch
    { "wy" => "网易云", "kw" => "酷我", "tx" => "QQ 音乐", "kg" => "酷狗", "mg" => "咪咕", _ => source };

    public async Task<(List<TrackItem> Tracks, List<string> Errors)> SearchAsync(string source, string keyword, int limit = 10, CancellationToken ct = default)
    {
        var sources = source == "all" ? Sources : [source];
        if (sources.Any(s => !Sources.Contains(s, StringComparer.Ordinal)))
            return ([], [$"未知曲库来源：{source}"]);
        var batches = await Task.WhenAll(sources.Select(async s =>
        {
            try { return (Source: s, Tracks: await SearchOneAsync(s, keyword, limit, ct), Error: (string?)null); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            { return (Source: s, Tracks: new List<TrackItem>(), Error: $"{DisplayName(s)}：{ex.Message}"); }
        }));
        return (batches.SelectMany(x => x.Tracks).GroupBy(x => x.CatalogTrackKey, StringComparer.Ordinal).Select(g => g.First()).ToList(),
            batches.Where(x => x.Error != null).Select(x => x.Error!).ToList());
    }

    private async Task<List<TrackItem>> SearchOneAsync(string source, string keyword, int limit, CancellationToken ct)
    {
        if (source == "wy") return Tag(await netease.SearchSongsAsync(keyword, limit, ct), source);
        if (source == "tx") return Tag(await qq.SearchSongsAsync(keyword, limit, ct), source);
        using var response = await Http.GetAsync(BuildUrl(source, keyword), HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 2_000_000)
            throw new InvalidOperationException("搜索响应超过 2 MB");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var limited = new MemoryStream();
        var chunk = new byte[16 * 1024]; int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        { limited.Write(chunk, 0, read); if (limited.Length > 2_000_000) throw new InvalidOperationException("搜索响应超过 2 MB"); }
        limited.Position = 0;
        using var doc = await JsonDocument.ParseAsync(limited, cancellationToken: ct);
        var root = doc.RootElement;
        var output = new List<TrackItem>();
        if (source == "kg")
        {
            if (root.TryGetProperty("error_code", out var errorCode) && errorCode.ValueKind == JsonValueKind.Number && errorCode.GetInt32() != 0)
                throw new InvalidOperationException($"酷狗接口错误（{errorCode.GetInt32()}）");
            var mapped = KugouSearchAdapter.Map(root, limit).ToList();
            if (mapped.Count == 0) throw new InvalidOperationException("酷狗接口未返回可用歌曲");
            foreach (var track in mapped) track.Id = StableLocalId(source, track.LXTrackId);
            return mapped;
        }
        IEnumerable<JsonElement> rows = source switch { "kw" => Array(root, "abslist"), "mg" => Array(root, "songResultData", "result"), _ => throw new InvalidOperationException("未知曲库来源") };
        foreach (var row in rows.Take(limit))
        {
            string id = source switch { "kw" => S(row, "MUSICRID").Replace("MUSIC_", "", StringComparison.OrdinalIgnoreCase), "kg" => S(row, "hash"), _ => First(S(row, "copyrightId"), S(row, "contentId"), S(row, "id")) };
            if (string.IsNullOrWhiteSpace(id)) continue;
            var name = Clean(source == "kw" ? S(row, "SONGNAME") : source == "kg" ? S(row, "songname") : S(row, "name"));
            var artist = Clean(source == "kw" ? S(row, "ARTIST") : source == "kg" ? S(row, "singername") : string.Join(" / ", Array(row, "singers").Select(x => S(x, "name"))));
            var album = Clean(source == "kw" ? S(row, "ALBUM") : source == "kg" ? S(row, "album_name") : string.Join(" / ", Array(row, "albums").Select(x => S(x, "name"))));
            long seconds = Number(S(row, "DURATION"));
            if (source == "kg") seconds = Number(S(row, "duration"));
            if (source == "mg") seconds = Number(First(S(row, "duration"), S(row, "songTimeLength"))) / (S(row, "songTimeLength").Length > 0 ? 1000 : 1);
            string cover = source == "kw" ? S(row, "web_albumpic_short") : source == "kg" ? S(row, "img") : S(Array(row, "imgItems").FirstOrDefault(), "img");
            output.Add(new TrackItem { Id = StableLocalId(source, id), Source = MusicSource.Netease,
                LXSourceId = source, LXTrackId = id,
                Name = name, Artists = artist, Album = album, DurationMs = seconds * 1000, CoverUrl = cover });
        }
        if (output.Count == 0) throw new InvalidOperationException("接口未返回可用歌曲");
        return output;
    }

    private static List<TrackItem> Tag(List<TrackItem> tracks, string source)
    { foreach (var t in tracks) { t.LXSourceId = source; t.LXTrackId = source == "wy" ? (t.NeteaseIdForFavorite > 0 ? t.NeteaseIdForFavorite : t.Id).ToString(CultureInfo.InvariantCulture) : t.ExternalId; if(source=="wy") t.NeteaseIdForFavorite = long.TryParse(t.LXTrackId, out var n) ? n : t.NeteaseIdForFavorite; if(source=="tx" && string.IsNullOrWhiteSpace(t.MediaMid)) t.MediaMid = t.LXTrackId; } return tracks; }
    private static long StableLocalId(string source, string id)
    { var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{source}:{id}")); return -Math.Max(1, BitConverter.ToInt64(bytes, 0) & long.MaxValue); }
    private static string BuildUrl(string source, string q) { var e = Uri.EscapeDataString(q); return source switch
    { "kw" => $"https://search.kuwo.cn/r.s?client=kt&all={e}&pn=0&rn=30&ver=kwplayer_ar_9.2.2.1&vipver=1&show_copyright_off=1&newver=1&ft=music&cluster=0&strategy=2012&encoding=utf8&rformat=json&vermerge=1&mobi=1&issubtitle=1",
      "kg" => $"https://songsearch.kugou.com/song_search_v2?keyword={e}&page=1&pagesize=30&format=json&showtype=1",
      "mg" => $"https://pd.musicapp.migu.cn/MIGUM2.0/v1.0/content/search_all.do?isCopyright=1&isCorrect=1&pageNo=1&pageSize=30&searchSwitch=%7B%22song%22%3A1%7D&text={e}&version=5.0.1", _ => throw new InvalidOperationException("未知曲库来源") }; }
    private static IEnumerable<JsonElement> Array(JsonElement root, params string[] path) { foreach(var p in path) { if(!root.TryGetProperty(p,out root)) return []; } return root.ValueKind==JsonValueKind.Array ? root.EnumerateArray().ToArray() : []; }
    private static string S(JsonElement e, string key) => e.TryGetProperty(key,out var v) ? v.ValueKind==JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
    private static string First(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
    private static long Number(string s) => long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static string Clean(string s) => System.Net.WebUtility.HtmlDecode(s).Trim();
}
